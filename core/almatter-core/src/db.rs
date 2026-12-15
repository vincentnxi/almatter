use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{Mutex, MutexGuard, OnceLock, PoisonError};

use rusqlite::{params, Connection, OptionalExtension};

use crate::models::{
    AuthenticatedUser, Channel, ChannelBookmark, ChannelFile, ChannelType, CustomEmoji, FileInfo, MentionEvent, Post, PostMetadata, Reaction,
    ReactionNotice, Team,
};

/// Locks the cache database. A lock is "poisoned" once a thread has panicked
/// while holding it, and the standard library then refuses every later one —
/// which here would have every request failing until the app was restarted,
/// over what was one failed request. Nothing about the database itself is in
/// doubt after that (SQLite keeps its own integrity, and `in_transaction`
/// rolls back whatever a panic interrupted), so the lock is taken regardless.
pub fn lock(db: &Mutex<Database>) -> MutexGuard<'_, Database> {
    db.lock().unwrap_or_else(PoisonError::into_inner)
}

/// Local SQLite cache: the source of truth the UI reads from, kept warm by
/// API responses (and, later, the WebSocket event stream) and readable in
/// full while offline.
pub struct Database {
    conn: Connection,
    /// The file behind this cache, so a damaged one can be replaced during
    /// a session (`recover_if_damaged`). None for an in-memory database.
    path: Option<PathBuf>,
}

impl Database {
    pub fn open(path: &str) -> rusqlite::Result<Self> {
        let conn = Connection::open(path)?;
        // Unlike most pragmas, `journal_mode` always returns the resulting
        // mode as a row — `pragma_update` rejects that ("did you mean to
        // call query?"), so this needs `pragma_update_and_check` instead.
        conn.pragma_update_and_check(None, "journal_mode", "WAL", |_row| Ok(()))?;
        // WAL already makes commits durable without a full fsync of the main
        // db file on every write; NORMAL (rather than the default FULL) skips
        // the extra fsync of the WAL file itself on each commit too, which is
        // still safe under WAL — SQLite's own docs recommend this pairing.
        conn.pragma_update(None, "synchronous", "NORMAL")?;
        // This is a cache mirroring eventually-consistent server data, not a
        // system enforcing its own integrity: a post can legitimately arrive
        // (e.g. over the WebSocket) before its channel or author has been
        // fetched. Enforced FKs would silently drop that data instead.
        conn.pragma_update(None, "foreign_keys", "OFF")?;

        // Start the reaction stamp counter above anything already stored, so
        // a restart cannot reissue a stamp an earlier run already used.
        if let Ok(highest) = conn.query_row(
            "SELECT COALESCE(MAX(write_seq), 0) FROM reactions",
            [],
            |row| row.get::<_, i64>(0),
        ) {
            REACTION_SEQ.fetch_max(highest, Ordering::SeqCst);
        }
        let db = Self { conn, path: Some(PathBuf::from(path)) };
        db.init_schema()?;
        Ok(db)
    }

    pub fn open_in_memory() -> rusqlite::Result<Self> {
        let conn = Connection::open_in_memory()?;
        let db = Self { conn, path: None };
        db.init_schema()?;
        Ok(db)
    }

    /// Runs `f` inside a single SQLite transaction instead of letting each
    /// statement it issues commit (and fsync) on its own — the difference
    /// between warming the cache for a channel full of messages taking tens
    /// of milliseconds instead of hundreds. `&self` is enough (no `&mut`
    /// needed for rusqlite's own `Connection::transaction`) since this whole
    /// database is already behind a `Mutex` guarding against concurrent use.
    ///
    /// Whatever ends the closure without a commit — an error, or a panic
    /// unwinding through it — rolls the transaction back. A panic used to leave
    /// it open, and every later `BEGIN` on this connection then failed with
    /// "cannot start a transaction within a transaction": the cache silently
    /// stopped being written for the rest of the session.
    pub fn in_transaction<T>(&self, f: impl FnOnce() -> rusqlite::Result<T>) -> rusqlite::Result<T> {
        struct RollbackUnlessCommitted<'a>(Option<&'a Connection>);
        impl Drop for RollbackUnlessCommitted<'_> {
            fn drop(&mut self) {
                if let Some(conn) = self.0 {
                    let _ = conn.execute_batch("ROLLBACK");
                }
            }
        }

        self.conn.execute_batch("BEGIN")?;
        let mut open = RollbackUnlessCommitted(Some(&self.conn));
        let value = f()?;
        self.conn.execute_batch("COMMIT")?;
        open.0 = None;
        Ok(value)
    }

    /// Makes this cache `account`'s, emptying it first when it held another
    /// account's — returns whether it did. `account` names both the server
    /// and the user, so a second server counts as another account too.
    ///
    /// The cache belongs to one account at a time. Before this, signing out
    /// and in as someone else on the same Windows session left the first
    /// person's messages in place, readable through the offline search, and
    /// their unsent messages queued — to be sent by the outbox under the new
    /// account's name. The same account signing back in (after its session
    /// ran out, say) keeps everything, its queued messages first of all.
    ///
    /// A cache that names no account yet predates this rule, and is taken to
    /// be the account signing in: emptying it would also throw away the
    /// messages an expired session leaves queued for exactly that sign-in.
    pub fn claim_for_account(&self, account: &str) -> rusqlite::Result<bool> {
        let previous: Option<String> = self
            .conn
            .query_row("SELECT value FROM sync_state WHERE key = 'account'", [], |row| row.get(0))
            .optional()?;
        let another_account = previous.as_deref().is_some_and(|previous| previous != account);

        self.in_transaction(|| {
            if another_account {
                for table in ACCOUNT_TABLES {
                    self.conn.execute(&format!("DELETE FROM {table}"), [])?;
                }
            }
            self.conn.execute(
                "INSERT INTO sync_state (key, value) VALUES ('account', ?1)
                 ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                params![account],
            )?;
            Ok(())
        })?;

        if another_account {
            // Deleted rows stay readable in the file's free pages, and in the
            // write-ahead log, until something overwrites them: rebuild the
            // file, then empty the log.
            self.conn.execute_batch("VACUUM")?;
            self.conn.query_row("PRAGMA wal_checkpoint(TRUNCATE)", [], |_| Ok(()))?;
        }
        Ok(another_account)
    }

    /// Opens the cache at `path`, starting a fresh one if the file there is
    /// damaged — a power cut mid-write, a full disk, a sector gone bad.
    /// Without this, every request failed on "failed to open the local cache
    /// database", signing in included, and the app stayed unusable until
    /// someone found and deleted the file by hand. Everything in it but the
    /// unsent messages can be fetched again from the server, and those are
    /// carried over to the new one when the damaged file still lets them
    /// be read (`Salvage`), and the damaged file is kept anyway, as
    /// `cache.sqlite3.damaged` (only the latest one), rather than deleted.
    /// Only SQLite's own verdict on the file counts: a file merely locked by
    /// another program is left alone, since replacing a healthy cache would
    /// lose the unsent messages for nothing.
    pub(crate) fn open_or_replace(path: &Path) -> rusqlite::Result<Self> {
        forget_old_damaged(path, std::time::SystemTime::now());
        match Self::open(&path.to_string_lossy()) {
            Err(error) if is_damaged_file(&error) => {
                log("cache", &format!("the cache database is damaged ({error}); starting a new one"));
                // Read-only, and closed again before the file is moved:
                // Windows will not rename a file something holds open.
                let salvage = Connection::open_with_flags(path, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)
                    .map(|conn| Salvage::read(&conn))
                    .unwrap_or_default();
                set_damaged_aside(path);
                let db = Self::open(&path.to_string_lossy())?;
                db.restore(&salvage);
                Ok(db)
            }
            other => other,
        }
    }

    /// Puts back what `Salvage::read` got out of a damaged cache. Best
    /// effort: a failure is logged, and the new cache is used as it is.
    fn restore(&self, salvage: &Salvage) {
        let restored = self.in_transaction(|| {
            for m in &salvage.outbox {
                self.conn.execute(
                    "INSERT OR IGNORE INTO outbox (local_id, channel_id, root_id, message, created_at, attempt_count)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
                    params![m.local_id, m.channel_id, m.root_id, m.message, m.created_at, m.attempt_count],
                )?;
            }
            if let Some(account) = &salvage.account {
                self.conn.execute(
                    "INSERT INTO sync_state (key, value) VALUES ('account', ?1)
                     ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                    params![account],
                )?;
            }
            Ok(())
        });
        match restored {
            Ok(()) => log("cache", &format!("carried {} unsent message(s) over to the new cache", salvage.outbox.len())),
            Err(e) => log("cache", &format!("could not carry the unsent messages over to the new cache: {e}")),
        }
    }

    fn init_schema(&self) -> rusqlite::Result<()> {
        self.conn.execute_batch(
            r#"
            CREATE TABLE IF NOT EXISTS teams (
                id           TEXT PRIMARY KEY,
                name         TEXT NOT NULL,
                display_name TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS channels (
                id              TEXT PRIMARY KEY,
                team_id         TEXT NOT NULL,
                name            TEXT NOT NULL,
                display_name    TEXT NOT NULL,
                channel_type    TEXT NOT NULL,
                unread_count    INTEGER NOT NULL DEFAULT 0,
                mention_count   INTEGER NOT NULL DEFAULT 0,
                total_msg_count INTEGER NOT NULL DEFAULT 0,
                last_post_at    INTEGER NOT NULL DEFAULT 0,
                msg_count       INTEGER NOT NULL DEFAULT 0,
                is_muted        INTEGER NOT NULL DEFAULT 0,
                header          TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS users (
                id         TEXT PRIMARY KEY,
                username   TEXT NOT NULL,
                nickname   TEXT NOT NULL DEFAULT '',
                first_name TEXT NOT NULL DEFAULT '',
                last_name  TEXT NOT NULL DEFAULT '',
                presence   TEXT NOT NULL DEFAULT 'offline'
            );

            CREATE TABLE IF NOT EXISTS posts (
                id          TEXT PRIMARY KEY,
                channel_id  TEXT NOT NULL,
                root_id     TEXT NOT NULL DEFAULT '',
                user_id     TEXT NOT NULL,
                message     TEXT NOT NULL,
                create_at   INTEGER NOT NULL,
                reply_count INTEGER NOT NULL DEFAULT 0,
                edit_at     INTEGER NOT NULL DEFAULT 0,
                embeds_json TEXT NOT NULL DEFAULT '[]',
                is_pinned   INTEGER NOT NULL DEFAULT 0,
                -- 1: came with the channel's history (a channel page, the
                -- live connection, a message sent). 0: an island, cached on
                -- its own by a search, a jump, a thread or the pinned panel;
                -- see `upsert_island_post`.
                in_history  INTEGER NOT NULL DEFAULT 1
            );
            CREATE INDEX IF NOT EXISTS idx_posts_channel ON posts(channel_id, create_at);
            CREATE INDEX IF NOT EXISTS idx_posts_root ON posts(root_id);

            -- Kept in sync via triggers so local search (not wired into the
            -- UI yet) has a ready index once it lands.
            CREATE VIRTUAL TABLE IF NOT EXISTS posts_fts USING fts5(
                message, content='posts', content_rowid='rowid'
            );
            CREATE TRIGGER IF NOT EXISTS posts_ai AFTER INSERT ON posts BEGIN
                INSERT INTO posts_fts(rowid, message) VALUES (new.rowid, new.message);
            END;
            CREATE TRIGGER IF NOT EXISTS posts_ad AFTER DELETE ON posts BEGIN
                INSERT INTO posts_fts(posts_fts, rowid, message) VALUES ('delete', old.rowid, old.message);
            END;
            CREATE TRIGGER IF NOT EXISTS posts_au AFTER UPDATE ON posts BEGIN
                INSERT INTO posts_fts(posts_fts, rowid, message) VALUES ('delete', old.rowid, old.message);
                INSERT INTO posts_fts(rowid, message) VALUES (new.rowid, new.message);
            END;

            CREATE TABLE IF NOT EXISTS reactions (
                post_id    TEXT NOT NULL,
                emoji_name TEXT NOT NULL,
                user_id    TEXT NOT NULL,
                -- A strictly increasing stamp for the order this row was
                -- written locally. It exists purely so channel_revision can
                -- tell "someone swapped their reaction" from "nothing
                -- happened": a swap is a removal plus an addition, which
                -- leaves the count unchanged. Neither MAX(rowid) nor a clock
                -- works here — SQLite reuses the rowid of a deleted row, and
                -- a swap easily lands inside the same millisecond.
                write_seq  INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (post_id, emoji_name, user_id)
            );

            CREATE TABLE IF NOT EXISTS files (
                id      TEXT PRIMARY KEY,
                post_id TEXT NOT NULL,
                name    TEXT NOT NULL,
                size    INTEGER NOT NULL DEFAULT 0,
                width   INTEGER NOT NULL DEFAULT 0,
                height  INTEGER NOT NULL DEFAULT 0,
                has_preview_image INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_files_post ON files(post_id);

            -- Offline outbox: messages composed while disconnected, replayed on reconnect.
            CREATE TABLE IF NOT EXISTS outbox (
                local_id     TEXT PRIMARY KEY,
                channel_id   TEXT NOT NULL,
                root_id      TEXT,
                message      TEXT NOT NULL,
                created_at   INTEGER NOT NULL,
                attempt_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS sync_state (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS custom_emoji (
                id   TEXT PRIMARY KEY,
                name TEXT NOT NULL
            );

            -- Mirrors the server's favorite_channel preferences, not an
            -- Almatter-only flag, so it's simply overwritten wholesale
            -- every time the real list is re-fetched.
            CREATE TABLE IF NOT EXISTS favorite_channels (
                channel_id TEXT PRIMARY KEY
            );

            -- The names this user gave channels for themselves, mirrored
            -- from the server's almatter_channel_alias preferences the same
            -- way favorite_channels mirrors favorite_channel.
            CREATE TABLE IF NOT EXISTS channel_aliases (
                channel_id TEXT PRIMARY KEY,
                alias      TEXT NOT NULL
            );

            -- A mention the WebSocket saw for the current user, waiting to
            -- be picked up (and cleared) by the UI's poll loop and turned
            -- into a desktop notification. INSERT OR IGNORE on the way in
            -- since the same post can occasionally be redelivered.
            CREATE TABLE IF NOT EXISTS mention_events (
                post_id    TEXT PRIMARY KEY,
                channel_id TEXT NOT NULL,
                author_id  TEXT NOT NULL,
                message    TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                is_mention INTEGER NOT NULL DEFAULT 0
            );

            -- Same queue, for someone reacting to one of this user's own
            -- messages. Kept apart from mention_events rather than folded
            -- into it: that table is keyed by post alone, and several people
            -- can react to the same message (or one person with several
            -- emoji) without any of those notifications swallowing another.
            CREATE TABLE IF NOT EXISTS reaction_events (
                post_id    TEXT NOT NULL,
                channel_id TEXT NOT NULL,
                user_id    TEXT NOT NULL,
                emoji_name TEXT NOT NULL,
                message    TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                PRIMARY KEY (post_id, user_id, emoji_name)
            );

            -- The last time each user was seen typing in each channel, per
            -- the WebSocket's `typing` events — read (and pruned of stale
            -- rows) by the UI's poll loop, never meant to persist beyond a
            -- few seconds' staleness. One row per (channel, user): a repeat
            -- typing event just bumps updated_at, it doesn't accumulate.
            CREATE TABLE IF NOT EXISTS typing_events (
                channel_id TEXT NOT NULL,
                user_id    TEXT NOT NULL,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (channel_id, user_id)
            );

            -- A group DM's member list (`GET /channels/{id}/members`),
            -- needed to build its display name and avatars since unlike a
            -- 1:1 DM, a GM channel's `name` isn't parseable into user ids.
            -- Replaced wholesale on every fetch, same story as
            -- favorite_channels.
            CREATE TABLE IF NOT EXISTS channel_participants (
                channel_id TEXT NOT NULL,
                user_id    TEXT NOT NULL,
                PRIMARY KEY (channel_id, user_id)
            );

            -- A channel's bookmarks (the bar under its header), the whole
            -- list as JSON in one row, replaced whole on every fetch. `rev`
            -- moves only when the list really changed: it is what the
            -- channel fingerprint carries, so the bar repaints when a
            -- colleague adds a bookmark and not on every refetch.
            CREATE TABLE IF NOT EXISTS channel_bookmarks (
                channel_id TEXT PRIMARY KEY,
                json       TEXT NOT NULL,
                rev        INTEGER NOT NULL
            );

            -- Where a channel's unbroken history starts in the cache (ms):
            -- every message posted since is in it. Older cached messages
            -- (pinned ones, the window around a search result) are islands,
            -- kept for their own panels but not shown in the channel. 0: the
            -- channel's very first message is in. No row: not known yet, and
            -- the whole cache is shown, as before this table.
            CREATE TABLE IF NOT EXISTS channel_history (
                channel_id   TEXT PRIMARY KEY,
                history_from INTEGER NOT NULL
            );
            "#,
        )?;

        // Lightweight migration for a database created before this column
        // existed (`CREATE TABLE IF NOT EXISTS` above only helps fresh
        // installs). Harmlessly fails with "duplicate column" once the
        // column is already there.
        let _ = self
            .conn
            .execute("ALTER TABLE posts ADD COLUMN reply_count INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE reactions ADD COLUMN write_seq INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE channels ADD COLUMN total_msg_count INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE channels ADD COLUMN last_post_at INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE channels ADD COLUMN msg_count INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE posts ADD COLUMN edit_at INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE mention_events ADD COLUMN is_mention INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE channels ADD COLUMN is_muted INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE channels ADD COLUMN header TEXT NOT NULL DEFAULT ''", []);
        let _ = self
            .conn
            .execute("ALTER TABLE posts ADD COLUMN embeds_json TEXT NOT NULL DEFAULT '[]'", []);
        let _ = self
            .conn
            .execute("ALTER TABLE posts ADD COLUMN is_pinned INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE files ADD COLUMN width INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE files ADD COLUMN height INTEGER NOT NULL DEFAULT 0", []);
        let _ = self
            .conn
            .execute("ALTER TABLE files ADD COLUMN has_preview_image INTEGER NOT NULL DEFAULT 0", []);
        // A cache from before this column: every message in it was shown as
        // the channel's history, so it is taken as such.
        let _ = self
            .conn
            .execute("ALTER TABLE posts ADD COLUMN in_history INTEGER NOT NULL DEFAULT 1", []);

        Ok(())
    }

    pub fn connection(&self) -> &Connection {
        &self.conn
    }

    // --- writes: called after every successful API fetch to keep the cache warm ---

    pub fn upsert_team(&self, team: &Team) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT INTO teams (id, name, display_name) VALUES (?1, ?2, ?3)
             ON CONFLICT(id) DO UPDATE SET name = excluded.name, display_name = excluded.display_name",
            params![team.id, team.name, team.display_name],
        )?;
        Ok(())
    }

    pub fn upsert_channel(&self, channel: &Channel) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT INTO channels (id, team_id, name, display_name, channel_type, total_msg_count, last_post_at, msg_count, mention_count, is_muted, header)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
             ON CONFLICT(id) DO UPDATE SET
                team_id = excluded.team_id,
                name = excluded.name,
                display_name = excluded.display_name,
                channel_type = excluded.channel_type,
                total_msg_count = excluded.total_msg_count,
                last_post_at = excluded.last_post_at,
                msg_count = excluded.msg_count,
                mention_count = excluded.mention_count,
                is_muted = excluded.is_muted,
                header = excluded.header",
            params![
                channel.id,
                channel.team_id,
                channel.name,
                channel.display_name,
                channel.channel_type.as_code(),
                channel.total_msg_count,
                channel.last_post_at,
                channel.msg_count,
                channel.mention_count,
                channel.is_muted,
                channel.header,
            ],
        )?;
        Ok(())
    }

    /// A live `channel_updated`: the channel's names, kind and header as the
    /// server now has them. Counts and read state stay as cached — the
    /// event's counts are the channel's totals, not this user's view. A
    /// channel not in the cache is left out (this user is not in it).
    /// True when a cached channel was changed.
    pub fn apply_channel_update(&self, channel: &Channel) -> rusqlite::Result<bool> {
        let updated = self.conn.execute(
            "UPDATE channels SET name = ?2, display_name = ?3, channel_type = ?4, header = ?5 WHERE id = ?1",
            params![
                channel.id,
                channel.name,
                channel.display_name,
                channel.channel_type.as_code(),
                channel.header,
            ],
        )?;
        Ok(updated > 0)
    }

    /// A live `update_team`, for a team already cached (one this user is
    /// in). True when it was; false leaves the cache untouched.
    pub fn apply_team_update(&self, team: &Team) -> rusqlite::Result<bool> {
        let updated = self.conn.execute(
            "UPDATE teams SET name = ?2, display_name = ?3 WHERE id = ?1",
            params![team.id, team.name, team.display_name],
        )?;
        Ok(updated > 0)
    }

    pub fn upsert_user(&self, user: &AuthenticatedUser) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT INTO users (id, username, nickname, first_name, last_name)
             VALUES (?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(id) DO UPDATE SET
                username = excluded.username,
                nickname = excluded.nickname,
                first_name = excluded.first_name,
                last_name = excluded.last_name",
            params![user.id, user.username, user.nickname, user.first_name, user.last_name],
        )?;
        Ok(())
    }

    /// Caches a message that came with the channel's history: a channel
    /// page, the live connection, a message just sent.
    pub fn upsert_post(&self, post: &Post) -> rusqlite::Result<()> {
        self.upsert_post_as(post, true)
    }

    /// Caches a message fetched on its own — a search result, the window
    /// around one, a thread, the pinned panel, a single message refetched.
    /// It may lie in a stretch of the channel the cache has a hole in: it is
    /// kept for its own panel, but neither shown in the channel nor taken as
    /// proof that the cache reaches back that far, until a channel page
    /// brings it in again. A message already in the history stays in it.
    pub fn upsert_island_post(&self, post: &Post) -> rusqlite::Result<()> {
        self.upsert_post_as(post, false)
    }

    fn upsert_post_as(&self, post: &Post, in_history: bool) -> rusqlite::Result<()> {
        // Serialization only fails for types that can't round-trip through
        // JSON at all (NaN floats, non-string map keys) — never the case
        // here, so an empty-embeds fallback is just defensive, not expected
        // to actually trigger.
        let embeds_json = serde_json::to_string(&post.metadata.embeds).unwrap_or_else(|_| "[]".to_string());
        self.conn.execute(
            "INSERT INTO posts (id, channel_id, root_id, user_id, message, create_at, reply_count, edit_at, embeds_json, is_pinned, in_history)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
             ON CONFLICT(id) DO UPDATE SET
                message = excluded.message,
                root_id = excluded.root_id,
                reply_count = excluded.reply_count,
                edit_at = excluded.edit_at,
                embeds_json = excluded.embeds_json,
                is_pinned = excluded.is_pinned,
                in_history = MAX(posts.in_history, excluded.in_history)",
            params![
                post.id,
                post.channel_id,
                post.root_id,
                post.user_id,
                post.message,
                post.create_at,
                post.reply_count,
                post.edit_at,
                embeds_json,
                post.is_pinned,
                in_history,
            ],
        )?;

        // Reactions and files ride along on the post — replace-in-full on
        // every upsert so removed reactions actually disappear from the
        // cache instead of accumulating forever.
        self.conn.execute("DELETE FROM reactions WHERE post_id = ?1", params![post.id])?;
        for r in &post.metadata.reactions {
            self.conn.execute(
                "INSERT OR IGNORE INTO reactions (post_id, emoji_name, user_id, write_seq) VALUES (?1, ?2, ?3, ?4)",
                params![post.id, r.emoji_name, r.user_id, self.next_reaction_seq()],
            )?;
        }

        self.conn.execute("DELETE FROM files WHERE post_id = ?1", params![post.id])?;
        for f in &post.metadata.files {
            self.conn.execute(
                "INSERT OR REPLACE INTO files (id, post_id, name, size, width, height, has_preview_image) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
                params![f.id, post.id, f.name, f.size, f.width, f.height, f.has_preview_image],
            )?;
        }

        Ok(())
    }

    /// Hands out the next write stamp for a reaction row. Seeded once per
    /// process from what the database already holds (see `open`), so a
    /// restart can never hand out a stamp that was used before; after that
    /// it is a plain in-memory counter, with no extra read per insert.
    fn next_reaction_seq(&self) -> i64 {
        REACTION_SEQ.fetch_add(1, Ordering::SeqCst) + 1
    }

    /// Records a reaction someone just added, from a live event. Ignored
    /// when the post isn't cached: the reactions table would otherwise
    /// collect rows pointing at nothing, and the next read of that post
    /// (once it IS cached) would show reactions it never fetched.
    pub fn add_cached_reaction(&self, post_id: &str, emoji_name: &str, user_id: &str) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT OR IGNORE INTO reactions (post_id, emoji_name, user_id, write_seq)
             SELECT ?1, ?2, ?3, ?4 WHERE EXISTS (SELECT 1 FROM posts WHERE id = ?1)",
            params![post_id, emoji_name, user_id, self.next_reaction_seq()],
        )?;
        Ok(())
    }

    pub fn remove_cached_reaction(&self, post_id: &str, emoji_name: &str, user_id: &str) -> rusqlite::Result<()> {
        self.conn.execute(
            "DELETE FROM reactions WHERE post_id = ?1 AND emoji_name = ?2 AND user_id = ?3",
            params![post_id, emoji_name, user_id],
        )?;
        Ok(())
    }

    /// Applies an edit to an already-cached post, touching only the text, the
    /// edit stamp and the pin flag. Deliberately NOT `upsert_post`: that one
    /// replaces a post's reactions and files wholesale from what it is handed,
    /// and a live `post_edited` event carries no metadata — so reusing it would
    /// silently wipe every reaction on the edited message.
    ///
    /// The pin flag is part of it because Mattermost pins and unpins a post by
    /// updating it, and announces that with the same `post_edited` event: the
    /// text and stamp come back unchanged, and only this flag says what
    /// happened. The event always carries the whole post, so absent means
    /// "not pinned", exactly as `Post` reads it.
    ///
    /// Link previews whose address is no longer in the edited text are
    /// dropped: someone who edits a link out of a message (a wrong or
    /// private one) must not leave its preview, and the fetch of its
    /// picture, behind until the next full refetch. A preview for a link
    /// the edit added arrives with that refetch, as before.
    ///
    /// A no-op when the post isn't cached, which is the normal case for a
    /// channel this user has never opened.
    pub fn update_post_text(&self, post_id: &str, message: &str, edit_at: i64, is_pinned: bool) -> rusqlite::Result<()> {
        self.conn.execute(
            "UPDATE posts SET message = ?2, edit_at = ?3, is_pinned = ?4 WHERE id = ?1",
            params![post_id, message, edit_at, is_pinned],
        )?;
        let embeds_json: Option<String> = self
            .conn
            .query_row("SELECT embeds_json FROM posts WHERE id = ?1", params![post_id], |row| row.get(0))
            .optional()?
            .flatten();
        if let Some(embeds_json) = embeds_json {
            if let Ok(embeds) = serde_json::from_str::<Vec<crate::models::PostEmbed>>(&embeds_json) {
                let count = embeds.len();
                let kept: Vec<_> = embeds
                    .into_iter()
                    .filter(|embed| embed.url.is_empty() || message.contains(embed.url.as_str()))
                    .collect();
                if kept.len() != count {
                    let kept_json = serde_json::to_string(&kept).unwrap_or_else(|_| "[]".to_string());
                    self.conn.execute(
                        "UPDATE posts SET embeds_json = ?2 WHERE id = ?1",
                        params![post_id, kept_json],
                    )?;
                }
            }
        }
        Ok(())
    }

    /// Removes a deleted message (and its reactions/files, since foreign
    /// keys aren't enforced — see `open`) from the cache, so it actually
    /// disappears from an already-painted channel/thread instead of lingering
    /// until the next full re-fetch overwrites it.
    pub fn delete_post(&self, post_id: &str) -> rusqlite::Result<()> {
        self.conn.execute("DELETE FROM reactions WHERE post_id = ?1", params![post_id])?;
        self.conn.execute("DELETE FROM files WHERE post_id = ?1", params![post_id])?;
        self.conn.execute("DELETE FROM posts WHERE id = ?1", params![post_id])?;
        Ok(())
    }

    /// Overwrites the cached favorites list wholesale — this always follows
    /// a fresh fetch of the server's actual current list, so there's
    /// nothing to reconcile incrementally.
    pub fn replace_favorite_channels(&self, channel_ids: &[String]) -> rusqlite::Result<()> {
        self.conn.execute("DELETE FROM favorite_channels", [])?;
        for id in channel_ids {
            self.conn.execute(
                "INSERT OR IGNORE INTO favorite_channels (channel_id) VALUES (?1)",
                params![id],
            )?;
        }
        Ok(())
    }

    /// Optimistic single-channel update — used right after the app's own
    /// toggle call succeeds, so the cache doesn't need a full re-fetch just
    /// to reflect one change.
    pub fn set_favorite_channel(&self, channel_id: &str, is_favorite: bool) -> rusqlite::Result<()> {
        if is_favorite {
            self.conn.execute(
                "INSERT OR IGNORE INTO favorite_channels (channel_id) VALUES (?1)",
                params![channel_id],
            )?;
        } else {
            self.conn
                .execute("DELETE FROM favorite_channels WHERE channel_id = ?1", params![channel_id])?;
        }
        Ok(())
    }

    pub fn cached_favorite_channel_ids(&self) -> rusqlite::Result<Vec<String>> {
        let mut stmt = self.conn.prepare("SELECT channel_id FROM favorite_channels")?;
        let rows = stmt.query_map([], |row| row.get(0))?;
        rows.collect()
    }

    /// Same wholesale overwrite as favorites: always follows a fresh fetch.
    pub fn replace_channel_aliases(&self, aliases: &[(String, String)]) -> rusqlite::Result<()> {
        self.conn.execute("DELETE FROM channel_aliases", [])?;
        for (channel_id, alias) in aliases {
            self.set_channel_alias(channel_id, alias)?;
        }
        Ok(())
    }

    /// An empty alias removes the row, matching the server side.
    pub fn set_channel_alias(&self, channel_id: &str, alias: &str) -> rusqlite::Result<()> {
        if alias.trim().is_empty() {
            self.conn
                .execute("DELETE FROM channel_aliases WHERE channel_id = ?1", params![channel_id])?;
        } else {
            self.conn.execute(
                "INSERT OR REPLACE INTO channel_aliases (channel_id, alias) VALUES (?1, ?2)",
                params![channel_id, alias],
            )?;
        }
        Ok(())
    }

    pub fn cached_channel_aliases(&self) -> rusqlite::Result<Vec<(String, String)>> {
        let mut stmt = self.conn.prepare("SELECT channel_id, alias FROM channel_aliases")?;
        let rows = stmt.query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?;
        rows.collect()
    }

    /// Overwrites one channel's cached member list wholesale — always
    /// follows a fresh `GET /channels/{id}/members` fetch, so (like
    /// favorites) there's nothing to reconcile incrementally.
    /// One transaction for the whole list: a channel of a few thousand
    /// members used to cost as many separate commits, with the database
    /// mutex held throughout, and a crash midway left half a list. Callers
    /// that already opened a transaction just get their statements added
    /// to it (SQLite has no nested `BEGIN`).
    pub fn replace_channel_participants(&self, channel_id: &str, user_ids: &[String]) -> rusqlite::Result<()> {
        let write = || {
            self.conn
                .execute("DELETE FROM channel_participants WHERE channel_id = ?1", params![channel_id])?;
            let mut insert = self
                .conn
                .prepare_cached("INSERT OR IGNORE INTO channel_participants (channel_id, user_id) VALUES (?1, ?2)")?;
            for user_id in user_ids {
                insert.execute(params![channel_id, user_id])?;
            }
            Ok(())
        };
        if self.conn.is_autocommit() {
            self.in_transaction(write)
        } else {
            write()
        }
    }

    pub fn cached_channel_participants(&self, channel_id: &str) -> rusqlite::Result<Vec<String>> {
        let mut stmt = self
            .conn
            .prepare("SELECT user_id FROM channel_participants WHERE channel_id = ?1")?;
        let rows = stmt.query_map(params![channel_id], |row| row.get(0))?;
        rows.collect()
    }

    pub fn upsert_custom_emoji(&self, emoji: &CustomEmoji) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT INTO custom_emoji (id, name) VALUES (?1, ?2)
             ON CONFLICT(id) DO UPDATE SET name = excluded.name",
            params![emoji.id, emoji.name],
        )?;
        Ok(())
    }

    pub fn cached_custom_emoji(&self) -> rusqlite::Result<Vec<CustomEmoji>> {
        let mut stmt = self.conn.prepare("SELECT id, name FROM custom_emoji ORDER BY name")?;
        let rows = stmt.query_map([], |row| Ok(CustomEmoji { id: row.get(0)?, name: row.get(1)? }))?;
        rows.collect()
    }

    /// Called by the WebSocket handler for every live `posted` event —
    /// widens the unread gap (total_msg_count vs msg_count) that drives the
    /// sidebar's bold/badge state, the same way a real fetch of the
    /// channel-members endpoint would once it next runs. The user's own
    /// message counts as already read, so the gap stays put for it. Either
    /// way last_post_at moves forward, which is what orders the DM list by
    /// recent activity. Returns false, changing nothing, when the channel
    /// isn't cached yet — the caller then has to fetch it.
    pub fn bump_channel_activity(
        &self,
        channel_id: &str,
        post_at: i64,
        own_post: bool,
        mentioned: bool,
    ) -> rusqlite::Result<bool> {
        let updated = self.conn.execute(
            "UPDATE channels SET total_msg_count = total_msg_count + 1,
                msg_count = msg_count + ?3,
                mention_count = mention_count + ?2,
                last_post_at = MAX(last_post_at, ?4)
             WHERE id = ?1",
            params![
                channel_id,
                if mentioned { 1 } else { 0 },
                if own_post { 1 } else { 0 },
                post_at
            ],
        )?;
        Ok(updated > 0)
    }

    /// Optimistic local update after a successful `mark_channel_viewed` —
    /// sets this channel's msg_count to its total_msg_count so it reads as
    /// fully caught up until the next real fetch confirms it.
    pub fn mark_channel_read(&self, channel_id: &str) -> rusqlite::Result<()> {
        self.conn.execute(
            "UPDATE channels SET msg_count = total_msg_count, mention_count = 0 WHERE id = ?1",
            params![channel_id],
        )?;
        Ok(())
    }

    /// The server's word on this user's read state for one channel, as
    /// carried by a live `post_unread` event (the channel was marked unread
    /// from another device).
    pub fn set_channel_read_state(&self, channel_id: &str, msg_count: i64, mention_count: i64) -> rusqlite::Result<()> {
        self.conn.execute(
            "UPDATE channels SET msg_count = ?2, mention_count = ?3 WHERE id = ?1",
            params![channel_id, msg_count, mention_count],
        )?;
        Ok(())
    }

    /// Called by the WebSocket handler the moment it sees a `posted` event
    /// mentioning the current user. `INSERT OR IGNORE` since the same post
    /// can occasionally be redelivered over the socket.
    pub fn enqueue_mention_event(
        &self,
        post_id: &str,
        channel_id: &str,
        author_id: &str,
        message: &str,
        created_at: i64,
        is_mention: bool,
    ) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT OR IGNORE INTO mention_events (post_id, channel_id, author_id, message, created_at, is_mention)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
            params![post_id, channel_id, author_id, message, created_at, is_mention],
        )?;
        Ok(())
    }

    /// Returns every queued notification and clears the queue — a drain, not
    /// a peek, since the UI's poll loop is the only reader and each one
    /// should only ever produce one notification.
    pub fn drain_mention_events(&self) -> rusqlite::Result<Vec<MentionEvent>> {
        let mut stmt = self.conn.prepare(
            "SELECT post_id, channel_id, author_id, message, created_at, is_mention
             FROM mention_events ORDER BY created_at ASC",
        )?;
        let rows = stmt.query_map([], |row| {
            Ok(MentionEvent {
                post_id: row.get(0)?,
                channel_id: row.get(1)?,
                author_id: row.get(2)?,
                message: row.get(3)?,
                created_at: row.get(4)?,
                is_mention: row.get(5)?,
            })
        })?;
        let events = rows.collect::<rusqlite::Result<Vec<_>>>()?;
        self.conn.execute("DELETE FROM mention_events", [])?;
        Ok(events)
    }

    /// Queues "someone reacted to your message". `INSERT OR IGNORE` for the
    /// same reason as mentions: the socket can redeliver an event.
    pub fn enqueue_reaction_event(
        &self,
        post_id: &str,
        channel_id: &str,
        user_id: &str,
        emoji_name: &str,
        message: &str,
        created_at: i64,
    ) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT OR IGNORE INTO reaction_events (post_id, channel_id, user_id, emoji_name, message, created_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
            params![post_id, channel_id, user_id, emoji_name, message, created_at],
        )?;
        Ok(())
    }

    /// Drops a queued reaction notification because the reaction itself was
    /// taken back. A misclick undone within the second or two before the
    /// UI's next poll shouldn't still light up the notification area.
    pub fn cancel_reaction_event(&self, post_id: &str, user_id: &str, emoji_name: &str) -> rusqlite::Result<()> {
        self.conn.execute(
            "DELETE FROM reaction_events WHERE post_id = ?1 AND user_id = ?2 AND emoji_name = ?3",
            params![post_id, user_id, emoji_name],
        )?;
        Ok(())
    }

    /// The reaction counterpart of `drain_mention_events` — also a drain,
    /// one notification per queued reaction and no more.
    pub fn drain_reaction_events(&self) -> rusqlite::Result<Vec<ReactionNotice>> {
        let mut stmt = self.conn.prepare(
            "SELECT post_id, channel_id, user_id, emoji_name, message, created_at
             FROM reaction_events ORDER BY created_at ASC",
        )?;
        let rows = stmt.query_map([], |row| {
            Ok(ReactionNotice {
                post_id: row.get(0)?,
                channel_id: row.get(1)?,
                user_id: row.get(2)?,
                emoji_name: row.get(3)?,
                message: row.get(4)?,
                created_at: row.get(5)?,
            })
        })?;
        let events = rows.collect::<rusqlite::Result<Vec<_>>>()?;
        self.conn.execute("DELETE FROM reaction_events", [])?;
        Ok(events)
    }

    /// Notes that `user_id` was just seen typing in `channel_id` — a repeat
    /// call for the same pair just bumps the timestamp rather than piling up.
    pub fn record_typing(&self, channel_id: &str, user_id: &str, now_millis: i64) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT INTO typing_events (channel_id, user_id, updated_at) VALUES (?1, ?2, ?3)
             ON CONFLICT(channel_id, user_id) DO UPDATE SET updated_at = excluded.updated_at",
            params![channel_id, user_id, now_millis],
        )?;
        Ok(())
    }

    /// Forgets that `user_id` was typing in `channel_id` — called when their
    /// message lands, so "X écrit…" goes away with it instead of lingering
    /// until the TTL runs out, as if they were already writing another one.
    /// Mattermost's own clients do the same on a `posted` event.
    pub fn clear_typing(&self, channel_id: &str, user_id: &str) -> rusqlite::Result<()> {
        self.conn.execute(
            "DELETE FROM typing_events WHERE channel_id = ?1 AND user_id = ?2",
            params![channel_id, user_id],
        )?;
        Ok(())
    }

    /// Who's currently typing in a channel — "currently" meaning a typing
    /// event arrived within `ttl_millis` of `now_millis`; Mattermost's own
    /// clients re-send one every couple of seconds while you keep typing, so
    /// a few seconds of TTL comfortably bridges the gap between them without
    /// leaving a stale "typing…" up long after someone actually stopped.
    /// Also opportunistically prunes rows older than that, so this table
    /// never grows unbounded over a long session.
    pub fn typing_users_for_channel(&self, channel_id: &str, now_millis: i64, ttl_millis: i64) -> rusqlite::Result<Vec<String>> {
        let cutoff = now_millis - ttl_millis;
        self.conn.execute("DELETE FROM typing_events WHERE updated_at < ?1", params![cutoff])?;
        let mut stmt = self
            .conn
            .prepare("SELECT user_id FROM typing_events WHERE channel_id = ?1 AND updated_at >= ?2")?;
        let rows = stmt.query_map(params![channel_id, cutoff], |row| row.get(0))?;
        rows.collect()
    }

    /// Fills in every post's `metadata` (reactions/files) from the cache —
    /// `cached_posts_for_channel`/`cached_thread_posts` return bare rows,
    /// this is the second pass that attaches what's related.
    ///
    /// Two queries for the whole batch rather than two per post. On a real
    /// 455-post channel the per-post version was 3.7 ms of the 5.8 ms the
    /// whole cached read cost — nearly two thirds of it — against 0.19 ms
    /// this way, because each post paid a fresh statement prepare and its
    /// own index descent. Chunked because every id becomes a bound
    /// parameter and SQLite caps how many one statement may carry.
    fn attach_metadata(&self, mut posts: Vec<Post>) -> rusqlite::Result<Vec<Post>> {
        if posts.is_empty() {
            return Ok(posts);
        }

        /// Well under SQLite's parameter ceiling, and large enough that a
        /// normal channel is one query rather than several.
        const CHUNK: usize = 400;

        let ids: Vec<String> = posts.iter().map(|p| p.id.clone()).collect();
        let mut reactions: HashMap<String, Vec<Reaction>> = HashMap::new();
        let mut files: HashMap<String, Vec<FileInfo>> = HashMap::new();

        for chunk in ids.chunks(CHUNK) {
            let placeholders = vec!["?"; chunk.len()].join(",");

            let mut stmt = self.conn.prepare_cached(&format!(
                "SELECT post_id, emoji_name, user_id FROM reactions WHERE post_id IN ({placeholders})"
            ))?;
            let rows = stmt.query_map(rusqlite::params_from_iter(chunk), |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    Reaction { emoji_name: row.get(1)?, user_id: row.get(2)? },
                ))
            })?;
            for row in rows {
                let (post_id, reaction) = row?;
                reactions.entry(post_id).or_default().push(reaction);
            }

            let mut stmt = self.conn.prepare_cached(&format!(
                "SELECT post_id, id, name, size, width, height, has_preview_image FROM files WHERE post_id IN ({placeholders})"
            ))?;
            let rows = stmt.query_map(rusqlite::params_from_iter(chunk), |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    FileInfo {
                        id: row.get(1)?,
                        name: row.get(2)?,
                        size: row.get(3)?,
                        width: row.get(4)?,
                        height: row.get(5)?,
                        has_preview_image: row.get(6)?,
                    },
                ))
            })?;
            for row in rows {
                let (post_id, file) = row?;
                files.entry(post_id).or_default().push(file);
            }
        }

        for post in &mut posts {
            post.metadata.reactions = reactions.remove(&post.id).unwrap_or_default();
            post.metadata.files = files.remove(&post.id).unwrap_or_default();
        }
        Ok(posts)
    }

    // --- reads: what makes the UI feel instant and work offline ---

    pub fn cached_teams(&self) -> rusqlite::Result<Vec<Team>> {
        let mut stmt = self
            .conn
            .prepare("SELECT id, name, display_name FROM teams ORDER BY display_name")?;
        let rows = stmt.query_map([], |row| {
            Ok(Team { id: row.get(0)?, name: row.get(1)?, display_name: row.get(2)? })
        })?;
        rows.collect()
    }

    /// DM/GM channels come back from the server with an empty `team_id` —
    /// they aren't scoped to any particular team — so `team_id = ''` is
    /// included alongside the requested team, or every direct message
    /// would silently disappear from a cache-only read (they're still
    /// present in a network read, since that fetches the whole
    /// per-team channel list as one batch regardless of each channel's
    /// own team_id).
    pub fn cached_channels_for_team(&self, team_id: &str) -> rusqlite::Result<Vec<Channel>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, team_id, name, display_name, channel_type, total_msg_count, last_post_at, msg_count, mention_count, is_muted, header FROM channels
             WHERE team_id = ?1 OR team_id = '' ORDER BY display_name",
        )?;
        let rows = stmt.query_map(params![team_id], |row| {
            let channel_type: String = row.get(4)?;
            Ok(Channel {
                id: row.get(0)?,
                team_id: row.get(1)?,
                name: row.get(2)?,
                display_name: row.get(3)?,
                channel_type: ChannelType::from_code(&channel_type).unwrap_or(ChannelType::Public),
                total_msg_count: row.get(5)?,
                last_post_at: row.get(6)?,
                msg_count: row.get(7)?,
                mention_count: row.get(8)?,
                is_muted: row.get(9)?,
                header: row.get(10)?,
            })
        })?;
        rows.collect()
    }

    /// Direct toggle after a successful server-side mute/unmute — cheaper
    /// than waiting for the next full channel refetch to reflect it.
    pub fn set_channel_muted(&self, channel_id: &str, muted: bool) -> rusqlite::Result<()> {
        self.conn.execute("UPDATE channels SET is_muted = ?1 WHERE id = ?2", params![muted, channel_id])?;
        Ok(())
    }

    /// Forgets the cached channels of one team (and the team-less direct and
    /// group conversations, which every team's list carries) that the server
    /// no longer lists for this user — a channel left, archived, or a
    /// conversation that went away — along with their messages. Returns how
    /// many channels went.
    ///
    /// `upsert_channel` only ever adds. Without this, a channel that had
    /// disappeared stayed in the cache for good, and since the sidebar is
    /// repainted from the cache whenever a badge moves, it came back a moment
    /// after the network refresh had (rightly) taken it out — a channel the
    /// user had left, listed again and failing to open.
    ///
    /// `keep_ids` must be the server's complete list for the team: the caller
    /// is the one place that knows the fetch succeeded and came back whole.
    pub fn remove_channels_not_in(&self, team_id: &str, keep_ids: &[String]) -> rusqlite::Result<usize> {
        let keep: std::collections::HashSet<&str> = keep_ids.iter().map(String::as_str).collect();
        let cached: Vec<String> = {
            let mut stmt = self
                .conn
                .prepare("SELECT id FROM channels WHERE team_id = ?1 OR team_id = ''")?;
            let rows = stmt.query_map(params![team_id], |row| row.get(0))?;
            rows.collect::<rusqlite::Result<_>>()?
        };

        let gone: Vec<&String> = cached.iter().filter(|id| !keep.contains(id.as_str())).collect();
        for id in &gone {
            // Foreign keys aren't enforced (see `open`), so what hangs off the
            // channel is removed by hand.
            self.conn.execute(
                "DELETE FROM reactions WHERE post_id IN (SELECT id FROM posts WHERE channel_id = ?1)",
                params![id],
            )?;
            self.conn.execute(
                "DELETE FROM files WHERE post_id IN (SELECT id FROM posts WHERE channel_id = ?1)",
                params![id],
            )?;
            self.conn.execute("DELETE FROM posts WHERE channel_id = ?1", params![id])?;
            self.conn.execute("DELETE FROM channel_participants WHERE channel_id = ?1", params![id])?;
            self.conn.execute("DELETE FROM channel_bookmarks WHERE channel_id = ?1", params![id])?;
            self.conn.execute("DELETE FROM channels WHERE id = ?1", params![id])?;
        }
        Ok(gone.len())
    }

    /// Forgets the cached messages of one channel that the server no longer
    /// has, judged against a freshly fetched page of its newest messages.
    /// Returns how many went.
    ///
    /// A deletion made while the app was closed, asleep or disconnected sends
    /// no event this app will ever see, and `upsert_post` only adds: the
    /// message stayed in the cache, painted again by the very next poll after
    /// the network fetch had (rightly) left it out, until it was a thousand
    /// messages old.
    ///
    /// What a page proves is limited to the span it covers. A cached message
    /// dated between the page's oldest and newest is either in it or gone;
    /// one older was simply not asked for, and one newer arrived after the
    /// page was cut — so both are left alone. The newest ten seconds of the
    /// span are left alone too: the server's clocks are not all the same one,
    /// and a message that has just arrived live must never be mistaken for a
    /// deleted one and vanish from the screen.
    ///
    /// Replies are only judged when the page itself holds some. A server that
    /// leaves them out of a channel's page would otherwise have every cached
    /// reply "deleted" each time the channel opened.
    pub fn remove_posts_missing_from(&self, channel_id: &str, fetched: &[Post]) -> rusqlite::Result<usize> {
        let (Some(oldest), Some(newest)) = (
            fetched.iter().map(|p| p.create_at).min(),
            fetched.iter().map(|p| p.create_at).max(),
        ) else {
            return Ok(0);
        };
        // Saturating: the stamps come from the server, and an absurd one must
        // not become an overflow panic while the database lock is held.
        let upper = newest.saturating_sub(RECENT_POST_MARGIN_MS);
        if upper < oldest {
            return Ok(0);
        }

        let replies_included = fetched.iter().any(Post::is_thread_reply);
        let listed: std::collections::HashSet<&str> = fetched.iter().map(|p| p.id.as_str()).collect();
        let cached: Vec<String> = {
            let mut stmt = self.conn.prepare(
                "SELECT id FROM posts
                 WHERE channel_id = ?1 AND create_at >= ?2 AND create_at <= ?3 AND (root_id = '' OR ?4)",
            )?;
            let rows = stmt.query_map(params![channel_id, oldest, upper, replies_included], |row| row.get(0))?;
            rows.collect::<rusqlite::Result<_>>()?
        };

        let gone: Vec<&String> = cached.iter().filter(|id| !listed.contains(id.as_str())).collect();
        for id in &gone {
            self.delete_post(id)?;
        }
        Ok(gone.len())
    }

    /// When the newest cached message of a channel older than `before` (ms)
    /// was posted. None if the cache holds nothing that old.
    ///
    /// Only messages that came with the channel's history count. Thread
    /// replies are left out, since a channel page may leave them out; pinned
    /// messages too, since the pinned panel caches them however old they
    /// are. Without that, the cache's newest message before a hole could be
    /// a pinned one from months ago, and the hole between the two — however
    /// short in truth — was filled up to the limit of a thousand messages.
    ///
    /// Once the channel's unbroken history is known (`history_from`), only
    /// messages in it count: anything older is an island.
    pub fn newest_root_post_before(&self, channel_id: &str, before: i64) -> rusqlite::Result<Option<i64>> {
        self.conn.query_row(
            "SELECT MAX(create_at) FROM posts
             WHERE channel_id = ?1 AND root_id = '' AND is_pinned = 0 AND in_history = 1 AND create_at < ?2
               AND create_at >= COALESCE((SELECT history_from FROM channel_history WHERE channel_id = ?1), ?3)",
            params![channel_id, before, i64::MIN],
            |row| row.get(0),
        )
    }

    /// Whether the cache already holds one of `ids` posted before `before`
    /// (ms) in the channel's unbroken history. Asked before a freshly
    /// fetched page is written in. Pinned messages do not count, for the
    /// reason given in `newest_root_post_before`.
    pub fn holds_any_post_before(&self, channel_id: &str, ids: &[&str], before: i64) -> rusqlite::Result<bool> {
        let mut stmt = self.conn.prepare_cached(
            "SELECT 1 FROM posts
             WHERE id = ?1 AND is_pinned = 0 AND in_history = 1 AND create_at < ?2
               AND create_at >= COALESCE((SELECT history_from FROM channel_history WHERE channel_id = ?3), ?4)",
        )?;
        for id in ids {
            if stmt.exists(params![id, before, channel_id, i64::MIN])? {
                return Ok(true);
            }
        }
        Ok(false)
    }

    /// Where the channel's unbroken history starts in the cache (see the
    /// `channel_history` table). None: not known yet.
    pub fn history_from(&self, channel_id: &str) -> rusqlite::Result<Option<i64>> {
        self.conn
            .query_row("SELECT history_from FROM channel_history WHERE channel_id = ?1", params![channel_id], |row| row.get(0))
            .optional()
    }

    pub fn set_history_from(&self, channel_id: &str, history_from: i64) -> rusqlite::Result<()> {
        self.conn.execute(
            "INSERT INTO channel_history (channel_id, history_from) VALUES (?1, ?2)
             ON CONFLICT(channel_id) DO UPDATE SET history_from = excluded.history_from",
            params![channel_id, history_from],
        )?;
        Ok(())
    }

    /// For a cache filled before `channel_history` existed: its messages
    /// were all shown as one history, so they are taken as one, pinned ones
    /// aside. None if it holds none.
    pub fn oldest_history_post(&self, channel_id: &str) -> rusqlite::Result<Option<i64>> {
        self.conn.query_row(
            "SELECT MIN(create_at) FROM posts WHERE channel_id = ?1 AND root_id = '' AND is_pinned = 0 AND in_history = 1",
            params![channel_id],
            |row| row.get(0),
        )
    }

    /// The oldest message of the channel's unbroken history, by id: where
    /// fetching older ones starts from.
    pub fn oldest_shown_post_id(&self, channel_id: &str) -> rusqlite::Result<Option<String>> {
        self.conn
            .query_row(
                "SELECT id FROM posts
                 WHERE channel_id = ?1 AND in_history = 1
                   AND create_at >= COALESCE((SELECT history_from FROM channel_history WHERE channel_id = ?1), ?2)
                 ORDER BY create_at ASC LIMIT 1",
                params![channel_id, i64::MIN],
                |row| row.get(0),
            )
            .optional()
    }

    /// Forgets a channel's cached messages older than `before` (ms), with
    /// the replies to them. For a hole too long to fill: what lies before it
    /// would be shown right next to what lies after, as if nothing had been
    /// said in between. Replies to a message that stays are kept, like in
    /// `prune_channel_posts`. Returns how many went.
    pub fn forget_posts_before(&self, channel_id: &str, before: i64) -> rusqlite::Result<usize> {
        let doomed: Vec<String> = {
            let mut stmt = self.conn.prepare(
                "SELECT id FROM posts
                 WHERE channel_id = ?1 AND create_at < ?2
                   AND (root_id = '' OR root_id NOT IN (
                       SELECT id FROM posts WHERE channel_id = ?1 AND create_at >= ?2
                   ))",
            )?;
            let rows = stmt.query_map(params![channel_id, before], |row| row.get(0))?;
            rows.collect::<rusqlite::Result<_>>()?
        };
        for id in &doomed {
            self.delete_post(id)?;
        }
        self.set_history_from(channel_id, before)?;
        Ok(doomed.len())
    }

    /// Keeps a channel's cached history bounded. Without this the posts
    /// table only ever grows: every read of a channel, every poll tick and
    /// every channel switch then costs a little more than the day before,
    /// which is what makes a client like this feel fine for a week and slow
    /// after a month. Only the newest `keep` posts of a channel survive.
    ///
    /// Thread replies are kept regardless of age when their root survives,
    /// so an open thread never loses its middle. Reactions and files go with
    /// the posts they belong to.
    pub fn prune_channel_posts(&self, channel_id: &str, keep: i64) -> rusqlite::Result<usize> {
        let doomed: Vec<String> = {
            let mut stmt = self.conn.prepare(
                "SELECT id FROM posts
                 WHERE channel_id = ?1
                   AND id NOT IN (
                       SELECT id FROM posts WHERE channel_id = ?1
                       ORDER BY create_at DESC LIMIT ?2
                   )
                   AND (root_id = '' OR root_id NOT IN (
                       SELECT id FROM posts WHERE channel_id = ?1
                       ORDER BY create_at DESC LIMIT ?2
                   ))",
            )?;
            let rows = stmt.query_map(params![channel_id, keep], |row| row.get(0))?;
            rows.collect::<rusqlite::Result<_>>()?
        };

        for id in &doomed {
            self.delete_post(id)?;
        }
        // The unbroken history now starts no earlier than what is left of it.
        if !doomed.is_empty() {
            if let (Some(from), Some(oldest)) = (self.history_from(channel_id)?, self.oldest_history_post(channel_id)?) {
                if oldest > from {
                    self.set_history_from(channel_id, oldest)?;
                }
            }
        }
        Ok(doomed.len())
    }

    /// A cheap fingerprint of what a channel currently holds, for the UI
    /// poll to ask "has anything changed?" without paying for the answer.
    /// Reading the channel in full costs ~2.3 ms and ~150 KB of JSON on a
    /// 455-post channel; this is ~0.06 ms and a dozen bytes, and the poll
    /// skips the full read whenever the fingerprint is unchanged — which is
    /// almost always, since most ticks happen with nobody posting.
    ///
    /// edit_at is in here alongside create_at, so a message edited by
    /// someone else now repaints too — it previously stayed stale until the
    /// channel was reopened. Reactions are deliberately NOT part of it:
    /// covering them would need a per-post lookup, the very cost this
    /// exists to avoid.
    pub fn channel_revision(&self, channel_id: &str) -> rusqlite::Result<ChannelRevision> {
        let (posts, last_create_at, last_edit_at, pinned) = self.conn.query_row(
            "SELECT COUNT(*), COALESCE(MAX(create_at), 0), COALESCE(MAX(edit_at), 0), COALESCE(SUM(is_pinned), 0)
             FROM posts WHERE channel_id = ?1",
            params![channel_id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
        )?;
        let (reactions, last_reaction_seq) = self.reaction_fingerprint_for_channel(channel_id)?;
        let bookmarks = self.channel_bookmarks_rev(channel_id)?;
        Ok(ChannelRevision { posts, last_create_at, last_edit_at, reactions, last_reaction_seq, pinned, bookmarks })
    }

    fn channel_bookmarks_rev(&self, channel_id: &str) -> rusqlite::Result<i64> {
        self.conn
            .query_row("SELECT rev FROM channel_bookmarks WHERE channel_id = ?1", params![channel_id], |row| row.get(0))
            .optional()
            .map(Option::unwrap_or_default)
    }

    /// Lays the server's bookmark list for a channel down in place of the
    /// cached one. Returns whether anything changed: an identical list
    /// leaves `rev` alone, so the bar doesn't repaint for nothing.
    ///
    /// The new `rev` is one past the highest of any channel, which is always
    /// past this channel's own, whatever was deleted in between.
    pub fn replace_channel_bookmarks(&self, channel_id: &str, bookmarks: &[ChannelBookmark]) -> rusqlite::Result<bool> {
        let json = serde_json::to_string(bookmarks).map_err(|e| rusqlite::Error::ToSqlConversionFailure(Box::new(e)))?;
        let current: Option<String> = self
            .conn
            .query_row("SELECT json FROM channel_bookmarks WHERE channel_id = ?1", params![channel_id], |row| row.get(0))
            .optional()?;
        if current.as_deref() == Some(json.as_str()) {
            return Ok(false);
        }
        self.conn.execute(
            "INSERT INTO channel_bookmarks (channel_id, json, rev)
             VALUES (?1, ?2, (SELECT COALESCE(MAX(rev), 0) + 1 FROM channel_bookmarks))
             ON CONFLICT(channel_id) DO UPDATE SET json = excluded.json, rev = excluded.rev",
            params![channel_id, json],
        )?;
        Ok(true)
    }

    /// The channel's bookmarks as last fetched, or none. A row this version
    /// can't read (written by a later one, say) reads as none rather than
    /// as an error: the next fetch replaces it.
    pub fn cached_channel_bookmarks(&self, channel_id: &str) -> rusqlite::Result<Vec<ChannelBookmark>> {
        let json: Option<String> = self
            .conn
            .query_row("SELECT json FROM channel_bookmarks WHERE channel_id = ?1", params![channel_id], |row| row.get(0))
            .optional()?;
        Ok(json.and_then(|json| serde_json::from_str(&json).ok()).unwrap_or_default())
    }

    /// The files attached to the channel's cached messages, newest first —
    /// what the channel files panel shows before the server answers, and
    /// all it shows offline. Only as complete as the cached history: the
    /// server's list, fetched next, also has the older ones.
    pub fn cached_channel_files(&self, channel_id: &str) -> rusqlite::Result<Vec<ChannelFile>> {
        let mut stmt = self.conn.prepare(
            "SELECT f.id, f.post_id, p.user_id, p.channel_id, p.create_at, f.name, f.size, f.has_preview_image
             FROM files f JOIN posts p ON p.id = f.post_id
             WHERE p.channel_id = ?1
             ORDER BY p.create_at DESC",
        )?;
        let rows = stmt.query_map(params![channel_id], |row| {
            let name: String = row.get(5)?;
            let extension = name.rsplit_once('.').map(|(_, ext)| ext.to_ascii_lowercase()).unwrap_or_default();
            Ok(ChannelFile {
                id: row.get(0)?,
                post_id: row.get(1)?,
                user_id: row.get(2)?,
                channel_id: row.get(3)?,
                create_at: row.get(4)?,
                delete_at: 0,
                name,
                extension,
                size: row.get(6)?,
                has_preview_image: row.get(7)?,
            })
        })?;
        rows.collect()
    }

    /// Count plus highest rowid, so all three reaction moves are visible:
    /// an add changes both, a removal changes the count, and an add paired
    /// with a removal between two polls still changes the highest rowid.
    /// A plain count alone would let that last pair cancel out.
    fn reaction_fingerprint_for_channel(&self, channel_id: &str) -> rusqlite::Result<(i64, i64)> {
        self.conn.query_row(
            "SELECT COUNT(*), COALESCE(MAX(r.write_seq), 0)
             FROM reactions r JOIN posts p ON p.id = r.post_id
             WHERE p.channel_id = ?1",
            params![channel_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
    }

    /// Same idea as channel_revision, for the open thread panel.
    pub fn thread_revision(&self, root_id: &str) -> rusqlite::Result<ChannelRevision> {
        let (posts, last_create_at, last_edit_at, pinned) = self.conn.query_row(
            "SELECT COUNT(*), COALESCE(MAX(create_at), 0), COALESCE(MAX(edit_at), 0), COALESCE(SUM(is_pinned), 0)
             FROM posts WHERE id = ?1 OR root_id = ?1",
            params![root_id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
        )?;
        let (reactions, last_reaction_seq) = self.conn.query_row(
            "SELECT COUNT(*), COALESCE(MAX(r.write_seq), 0)
             FROM reactions r JOIN posts p ON p.id = r.post_id
             WHERE p.id = ?1 OR p.root_id = ?1",
            params![root_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )?;
        // Bookmarks belong to the channel, not to a thread.
        Ok(ChannelRevision { posts, last_create_at, last_edit_at, reactions, last_reaction_seq, pinned, bookmarks: 0 })
    }

    pub fn cached_posts_for_channel(&self, channel_id: &str) -> rusqlite::Result<Vec<Post>> {
        let mut stmt = self.conn.prepare(
            "SELECT p.id, p.channel_id, p.root_id, p.user_id, p.message, p.create_at,
                    (SELECT COUNT(*) FROM posts r WHERE r.root_id = p.id) AS reply_count, p.edit_at, p.embeds_json, p.is_pinned
             FROM posts p
             WHERE p.channel_id = ?1 AND p.in_history = 1
               AND p.create_at >= COALESCE((SELECT history_from FROM channel_history WHERE channel_id = ?1), ?2)
             ORDER BY p.create_at ASC",
        )?;
        // Only the unbroken history (see `channel_history`): an old pinned
        // message or the window around a search result stays cached for its
        // own panel, but shown here it sat right above messages from weeks
        // later, as if it had come just before them.
        let rows = stmt.query_map(params![channel_id, i64::MIN], Self::post_from_row)?;
        self.attach_metadata(rows.collect::<rusqlite::Result<Vec<_>>>()?)
    }

    /// One message by id, straight from the cache. Reactions and files are
    /// deliberately not attached: the only caller wants the author and the
    /// text, to decide whether a reaction landed on this user's own message.
    pub fn cached_post(&self, post_id: &str) -> rusqlite::Result<Option<Post>> {
        self.conn
            .query_row(
                "SELECT p.id, p.channel_id, p.root_id, p.user_id, p.message, p.create_at,
                        (SELECT COUNT(*) FROM posts r WHERE r.root_id = p.id) AS reply_count, p.edit_at, p.embeds_json, p.is_pinned
                 FROM posts p WHERE p.id = ?1",
                params![post_id],
                Self::post_from_row,
            )
            .optional()
    }

    /// The root post plus all its replies, oldest first — what the thread
    /// panel shows.
    pub fn cached_thread_posts(&self, root_id: &str) -> rusqlite::Result<Vec<Post>> {
        let mut stmt = self.conn.prepare(
            "SELECT p.id, p.channel_id, p.root_id, p.user_id, p.message, p.create_at,
                    (SELECT COUNT(*) FROM posts r WHERE r.root_id = p.id) AS reply_count, p.edit_at, p.embeds_json, p.is_pinned
             FROM posts p
             WHERE p.id = ?1 OR p.root_id = ?1 ORDER BY p.create_at ASC",
        )?;
        let rows = stmt.query_map(params![root_id], Self::post_from_row)?;
        self.attach_metadata(rows.collect::<rusqlite::Result<Vec<_>>>()?)
    }

    /// The channel's pinned posts, newest first — the order the pinned panel
    /// reads in, and the same one the official client uses.
    pub fn cached_pinned_posts(&self, channel_id: &str) -> rusqlite::Result<Vec<Post>> {
        let mut stmt = self.conn.prepare(
            "SELECT p.id, p.channel_id, p.root_id, p.user_id, p.message, p.create_at,
                    (SELECT COUNT(*) FROM posts r WHERE r.root_id = p.id) AS reply_count, p.edit_at, p.embeds_json, p.is_pinned
             FROM posts p
             WHERE p.channel_id = ?1 AND p.is_pinned = 1 ORDER BY p.create_at DESC",
        )?;
        let rows = stmt.query_map(params![channel_id], Self::post_from_row)?;
        self.attach_metadata(rows.collect::<rusqlite::Result<Vec<_>>>()?)
    }

    /// Wipes the channel's pinned flags so a freshly fetched pinned list can
    /// be laid down over the top.
    ///
    /// The server's pinned endpoint reports only what IS pinned, never what
    /// stopped being — so a post someone else unpinned is recognised purely
    /// by its absence from the answer. Without this, an unpinned post would
    /// stay flagged locally until something else happened to refetch it.
    pub fn clear_pinned_for_channel(&self, channel_id: &str) -> rusqlite::Result<()> {
        self.conn.execute(
            "UPDATE posts SET is_pinned = 0 WHERE channel_id = ?1 AND is_pinned = 1",
            params![channel_id],
        )?;
        Ok(())
    }

    /// Local full-text search across every cached message, any channel or
    /// team — instant and works offline, but only covers what's actually
    /// been cached (recently viewed channels' recent history), unlike the
    /// server-side search this backs up.
    pub fn search_posts(&self, query: &str, limit: i64) -> rusqlite::Result<Vec<Post>> {
        let fts_query = Self::fts_match_query(query);
        if fts_query.is_empty() {
            return Ok(Vec::new());
        }
        let mut stmt = self.conn.prepare(
            "SELECT p.id, p.channel_id, p.root_id, p.user_id, p.message, p.create_at,
                    (SELECT COUNT(*) FROM posts r WHERE r.root_id = p.id) AS reply_count, p.edit_at, p.embeds_json, p.is_pinned
             FROM posts_fts f
             JOIN posts p ON p.rowid = f.rowid
             WHERE posts_fts MATCH ?1
             ORDER BY p.create_at DESC
             LIMIT ?2",
        )?;
        let rows = stmt.query_map(params![fts_query, limit], Self::post_from_row)?;
        self.attach_metadata(rows.collect::<rusqlite::Result<Vec<_>>>()?)
    }

    /// Turns free-form user input into a safe FTS5 MATCH expression: each
    /// word becomes a quoted prefix search, ANDed together. Quoting is what
    /// keeps this safe — it neutralizes FTS5's own query syntax (`-`, `*`,
    /// unbalanced `"`, ...) so a search for e.g. `C++ "great"` can't turn
    /// into a syntax error instead of a search.
    fn fts_match_query(raw: &str) -> String {
        raw.split_whitespace()
            .map(|word| format!("\"{}\"*", word.replace('"', "\"\"")))
            .collect::<Vec<_>>()
            .join(" ")
    }

    fn post_from_row(row: &rusqlite::Row) -> rusqlite::Result<Post> {
        let embeds_json: String = row.get(8)?;
        let embeds = serde_json::from_str(&embeds_json).unwrap_or_default();
        Ok(Post {
            id: row.get(0)?,
            channel_id: row.get(1)?,
            root_id: row.get(2)?,
            user_id: row.get(3)?,
            message: row.get(4)?,
            create_at: row.get(5)?,
            reply_count: row.get(6)?,
            edit_at: row.get(7)?,
            is_pinned: row.get(9)?,
            metadata: PostMetadata { embeds, ..Default::default() },
        })
    }

    pub fn cached_users(&self, user_ids: &[String]) -> rusqlite::Result<Vec<AuthenticatedUser>> {
        user_ids
            .iter()
            .filter_map(|id| self.cached_user(id).transpose())
            .collect()
    }

    pub fn cached_user(&self, user_id: &str) -> rusqlite::Result<Option<AuthenticatedUser>> {
        self.conn
            .query_row(
                "SELECT id, username, nickname, first_name, last_name FROM users WHERE id = ?1",
                params![user_id],
                |row| {
                    Ok(AuthenticatedUser {
                        id: row.get(0)?,
                        username: row.get(1)?,
                        email: String::new(),
                        nickname: row.get(2)?,
                        first_name: row.get(3)?,
                        last_name: row.get(4)?,
                    })
                },
            )
            .optional()
    }
}

/// How much of the newest end of a fetched page `remove_posts_missing_from`
/// leaves alone, in milliseconds.
const RECENT_POST_MARGIN_MS: i64 = 10_000;

/// Hands out strictly increasing stamps for reaction rows — see the
/// `write_seq` column. Process-wide rather than per-connection: there is one
/// cache database per process, and a single counter is what makes the
/// stamps comparable across every write that reaches it.
static REACTION_SEQ: AtomicI64 = AtomicI64::new(0);

/// A cheap fingerprint of a channel's (or thread's) cached contents. Every
/// field is derived from the data itself rather than maintained by hand, so
/// it cannot go stale because some write path forgot to bump a counter — a
/// fingerprint that misses a change means a message or a reaction that
/// never appears on screen.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ChannelRevision {
    pub posts: i64,
    pub last_create_at: i64,
    pub last_edit_at: i64,
    pub reactions: i64,
    pub last_reaction_seq: i64,
    /// How many of the channel's posts are pinned. Part of the fingerprint
    /// because pinning changes neither create_at nor edit_at, so nothing
    /// else here would move when a colleague pins something.
    pub pinned: i64,
    /// The channel's bookmark list stamp (`channel_bookmarks.rev`), 0 with
    /// none cached. The one field kept by hand rather than derived — but by
    /// the single write path there is, `replace_channel_bookmarks`.
    pub bookmarks: i64,
}

/// Every table holding something of the signed-in account's — all of them,
/// `sync_state` included; the search index follows `posts` by its triggers.
/// A table added to the schema belongs here unless it holds nothing of an
/// account's.
const ACCOUNT_TABLES: &[&str] = &[
    "teams",
    "channels",
    "users",
    "posts",
    "reactions",
    "files",
    "outbox",
    "sync_state",
    "custom_emoji",
    "favorite_channels",
    "channel_aliases",
    "mention_events",
    "reaction_events",
    "typing_events",
    "channel_participants",
    "channel_bookmarks",
    "channel_history",
];

fn app_data_dir() -> PathBuf {
    data_dir().0.clone()
}

/// SQLite saying the file is not a database it can read — as opposed to one it
/// cannot reach right now (locked, busy, no permission).
pub(crate) fn is_damaged_file(error: &rusqlite::Error) -> bool {
    matches!(
        error,
        rusqlite::Error::SqliteFailure(failure, _)
            if matches!(failure.code, rusqlite::ErrorCode::DatabaseCorrupt | rusqlite::ErrorCode::NotADatabase)
    )
}

/// Replaces a cache file found damaged during the session, and returns
/// whether it did — see `Account::recover_if_damaged`, which decides when.
/// Damage found at startup was already handled by `open_or_replace`; this is
/// the same for damage that shows up later — a page of the file gone bad
/// under a running app. Without it every call touching that page kept
/// failing until the app was restarted: channels or messages missing, and
/// nothing said why.
///
/// Same steps as at startup: what only this machine knows (unsent messages,
/// whose cache it is) is read out, the damaged file is set aside, a new one
/// takes its place and gets them back. Everything else is fetched again from
/// the server, which the account's `cache_resets` tells the UI to do. If no
/// new file can be created, the rest of the session runs on a cache in
/// memory.
///
/// Takes the lock: must not be called while holding it.
pub(crate) fn replace_damaged(db: &Mutex<Database>) -> bool {
    let mut cache = lock(db);
    let Some(path) = cache.path.clone() else {
        // An in-memory cache has no file to replace.
        return false;
    };
    let salvage = Salvage::read(&cache.conn);
    let in_memory = match Database::open_in_memory() {
        Ok(in_memory) => in_memory,
        Err(e) => {
            log("cache", &format!("the cache database is damaged, but no replacement could be made: {e}"));
            return false;
        }
    };
    // The old connection is closed first: Windows will not rename a file
    // something holds open.
    drop(std::mem::replace(&mut *cache, in_memory));
    log("cache", "the cache database was found damaged during the session; starting a new one");
    set_damaged_aside(&path);
    match Database::open(&path.to_string_lossy()) {
        Ok(fresh) => *cache = fresh,
        Err(e) => log("cache", &format!("could not create a new cache file ({e}); keeping this session's cache in memory")),
    }
    cache.restore(&salvage);
    true
}

/// What a damaged cache holds that the server cannot give back: messages
/// written but not sent yet, and whose cache it is (`claim_for_account`
/// would otherwise take the next sign-in for a first one). Read row by row,
/// keeping whatever comes out before a damaged page stops the reading.
#[derive(Default)]
struct Salvage {
    outbox: Vec<crate::sync::OutboxMessage>,
    account: Option<String>,
}

impl Salvage {
    fn read(conn: &Connection) -> Self {
        let mut outbox = Vec::new();
        if let Ok(mut statement) =
            conn.prepare("SELECT local_id, channel_id, root_id, message, created_at, attempt_count FROM outbox")
        {
            if let Ok(mut rows) = statement.query([]) {
                while let Ok(Some(row)) = rows.next() {
                    let message = (|| {
                        Ok::<_, rusqlite::Error>(crate::sync::OutboxMessage {
                            local_id: row.get(0)?,
                            channel_id: row.get(1)?,
                            root_id: row.get(2)?,
                            message: row.get(3)?,
                            created_at: row.get(4)?,
                            attempt_count: row.get(5)?,
                        })
                    })();
                    if let Ok(message) = message {
                        outbox.push(message);
                    }
                }
            }
        }
        let account = conn
            .query_row("SELECT value FROM sync_state WHERE key = 'account'", [], |row| row.get(0))
            .ok();
        Self { outbox, account }
    }
}

/// Moves a damaged cache out of the way, with its write-ahead log: replayed
/// into a new, empty file, a log from the old one would damage that too. The
/// shared-memory index is rebuilt from scratch by SQLite and simply deleted.
fn set_damaged_aside(path: &Path) {
    let with_suffix = |suffix: &str| {
        let mut name = path.as_os_str().to_owned();
        name.push(suffix);
        PathBuf::from(name)
    };
    for (from, to) in [("", ".damaged"), ("-wal", ".damaged-wal")] {
        let (from, to) = (with_suffix(from), with_suffix(to));
        let _ = std::fs::remove_file(&to);
        if from.exists() {
            if let Err(e) = std::fs::rename(&from, &to) {
                log("cache", &format!("could not set {} aside: {e}", from.display()));
                let _ = std::fs::remove_file(&from);
            } else {
                // Dated the day it was set aside, which is what
                // `forget_old_damaged` counts from: a rename keeps the date
                // of the last write, which may be long before.
                let stamped = std::fs::File::options()
                    .write(true)
                    .open(&to)
                    .and_then(|file| file.set_modified(std::time::SystemTime::now()));
                if let Err(e) = stamped {
                    log("cache", &format!("could not date {}: {e}", to.display()));
                }
            }
        }
    }
    let _ = std::fs::remove_file(with_suffix("-shm"));
}

/// How long a damaged cache set aside is kept. Long enough to look into a
/// damage reported soon after; past that it is only a copy of private
/// messages sitting on the disk, since the unsent ones were already carried
/// over to the new cache and the rest comes back from the server.
const DAMAGED_KEPT_FOR: std::time::Duration = std::time::Duration::from_secs(7 * 24 * 60 * 60);

/// Deletes the damaged cache set aside next to `path`, with its log, once it
/// is older than `DAMAGED_KEPT_FOR`. Checked at each start. A file whose date
/// can't be read is left alone.
fn forget_old_damaged(path: &Path, now: std::time::SystemTime) {
    for suffix in [".damaged", ".damaged-wal"] {
        let mut name = path.as_os_str().to_owned();
        name.push(suffix);
        let file = PathBuf::from(name);
        let Ok(modified) = std::fs::metadata(&file).and_then(|m| m.modified()) else {
            continue;
        };
        if now.duration_since(modified).is_ok_and(|age| age > DAMAGED_KEPT_FOR) {
            match std::fs::remove_file(&file) {
                Ok(()) => log("cache", &format!("deleted the damaged cache{suffix} set aside more than 7 days ago")),
                Err(e) => log("cache", &format!("could not delete the damaged cache{suffix}: {e}")),
            }
        }
    }
}

/// The folder in use, and why it isn't the intended one if the move away from
/// the old location failed. Settled once per run, on first use, so that every
/// path handed out during a run agrees — and before the database opens, since
/// `open_default` asks for it first. The failure is kept rather than logged
/// here because `log` itself needs this folder.
fn data_dir() -> &'static (PathBuf, Option<std::io::Error>) {
    static DIR: OnceLock<(PathBuf, Option<std::io::Error>)> = OnceLock::new();
    DIR.get_or_init(|| {
        // A development build started with ALMATTER_DEV_PROFILE keeps its
        // data apart from the installed app's (see the app's AppFolders). A
        // release build never reads the variable.
        #[cfg(all(debug_assertions, not(test)))]
        if let Some(profile) = std::env::var_os("ALMATTER_DEV_PROFILE").filter(|p| !p.is_empty()) {
            let dir = PathBuf::from(profile).join("data");
            make_private(&dir);
            return (dir, None);
        }
        let settled = match directories::ProjectDirs::from("com", "Almatter", "Almatter") {
            // Unit tests share the real app's paths (see `log`); they must not
            // carry its data off.
            Some(dirs) if cfg!(test) => (dirs.data_local_dir().to_path_buf(), None),
            Some(dirs) => settle_data_dir(dirs.data_dir(), dirs.data_local_dir()),
            None => (PathBuf::from("."), None),
        };
        make_private(&settled.0);
        settled
    })
}

/// Creates the folder if needed and, on Linux and macOS, makes it reachable
/// by its owner only (rwx------). Everything Almatter keeps sits under it:
/// the messages in the cache database, attachments, avatars, core.log. Left
/// to the defaults, the folder is readable by every account on the machine
/// whenever the home folder is too — the rule on Debian, and on Ubuntu
/// before 21.04. One closed folder is enough: what is inside cannot be
/// reached through it, whatever its own permissions. Windows needs nothing
/// here: a folder under the user's AppData already admits only that user,
/// SYSTEM and the administrators. Best effort, like `log`.
pub(crate) fn make_private(dir: &Path) {
    if dir == Path::new(".") {
        return;
    }
    let _ = std::fs::create_dir_all(dir);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700));
    }
}

/// Everything here used to live in `old`, Windows' roaming profile: on a
/// machine that really roams, that copies messages and attachments to a
/// server at every sign-out, and a live SQLite file with them. `new` is the
/// local equivalent, and the same folder as `old` on Linux.
///
/// The folder is moved in one rename, since the outbox's unsent messages are
/// in the database and can't be fetched again. If that fails (a file still
/// open) nothing has moved: this run stays on `old` and the next one tries
/// again, rather than starting from an empty cache that would then take over
/// for good.
///
/// A rename can't cross drives, and a roaming profile redirected to a network
/// share — the very setup this move is for — is always on another one. There
/// the folder is copied instead (see `copy_data_dir`), then the old one
/// deleted.
fn settle_data_dir(old: &Path, new: &Path) -> (PathBuf, Option<std::io::Error>) {
    if old == new || !old.exists() {
        return (new.to_path_buf(), None);
    }
    if new.exists() {
        // A copy that couldn't delete the old folder marked it, and the
        // next runs finish the job. An unmarked one is left alone: the new
        // folder wins, the old one isn't merged in.
        if old.join(MOVED_MARKER).exists() && remove_moved_dir(old) {
            remove_empty_parents(old);
        }
        return (new.to_path_buf(), None);
    }
    let moved = new.parent().map_or(Ok(()), std::fs::create_dir_all).and_then(|()| std::fs::rename(old, new));
    match moved {
        Ok(()) => {
            remove_empty_parents(old);
            (new.to_path_buf(), None)
        }
        // Another Almatter starting at the same moment moved it first.
        Err(_) if new.exists() || !old.exists() => (new.to_path_buf(), None),
        Err(error) if error.kind() == std::io::ErrorKind::CrossesDevices => match copy_data_dir(old, new) {
            Ok(()) => (new.to_path_buf(), None),
            Err(_) if new.exists() => (new.to_path_buf(), None),
            Err(error) => (old.to_path_buf(), Some(error)),
        },
        Err(error) => (old.to_path_buf(), Some(error)),
    }
}

/// Left in the old folder when a cross-drive move copied it but couldn't
/// delete it all: says it is a leftover, safe to delete on a later run.
const MOVED_MARKER: &str = "moved-to-local-folder";

/// Deletes an old folder already copied over, the marker last: if anything
/// in it can't go (a file open in another program), the marker is still
/// there for the next run to try again. Returns whether the folder is gone.
fn remove_moved_dir(old: &Path) -> bool {
    let Ok(entries) = std::fs::read_dir(old) else {
        return !old.exists();
    };
    let mut all_gone = true;
    for entry in entries.flatten() {
        if entry.file_name() == MOVED_MARKER {
            continue;
        }
        let path = entry.path();
        let gone = match entry.file_type() {
            Ok(kind) if kind.is_dir() => std::fs::remove_dir_all(&path),
            _ => std::fs::remove_file(&path),
        };
        all_gone &= gone.is_ok();
    }
    all_gone && std::fs::remove_dir_all(old).is_ok()
}

/// The two `Almatter` folders above the old one, now empty — `remove_dir`
/// leaves them alone otherwise.
fn remove_empty_parents(old: &Path) {
    for parent in old.ancestors().skip(1).take(2) {
        let _ = std::fs::remove_dir(parent);
    }
}

/// Copies `old` to `new` when a rename can't. The database is held open for
/// the whole copy, letting nothing else write to it — an Almatter still
/// running on it refuses the move (this run stays on `old` and the next one
/// tries again), and none can start writing to it halfway through. The copy
/// lands in a temporary folder next to `new` and takes its name only once
/// complete, so a crash midway leaves no half-filled `new` to take over.
/// The old folder is deleted last; what can't be deleted is marked as a
/// leftover for the next run.
fn copy_data_dir(old: &Path, new: &Path) -> std::io::Result<()> {
    let db_file = old.join("cache.sqlite3");
    let _db_held = if db_file.exists() { Some(open_unshared(&db_file)?) } else { None };

    let parent = new.parent().unwrap_or(Path::new("."));
    let name = new.file_name().map_or_else(|| "data".into(), |n| n.to_string_lossy().into_owned());
    let staging = parent.join(format!("{name}.moving-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&staging);
    let copied = copy_tree(old, &staging).and_then(|()| std::fs::rename(&staging, new));
    if let Err(error) = copied {
        let _ = std::fs::remove_dir_all(&staging);
        return Err(error);
    }

    drop(_db_held);
    let _ = std::fs::write(old.join(MOVED_MARKER), b"");
    if remove_moved_dir(old) {
        remove_empty_parents(old);
    }
    Ok(())
}

/// Opens `path` so that others may read it but not write to it, or fails if
/// someone already has it open for writing. Windows only enforces this; on
/// Linux and macOS the old and new folders are the same, so no copy happens.
fn open_unshared(path: &Path) -> std::io::Result<std::fs::File> {
    let mut options = std::fs::OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_READ: u32 = 0x1;
        options.share_mode(FILE_SHARE_READ);
    }
    options.open(path)
}

/// Copies a folder tree, checking each file arrived whole. Links are
/// skipped: the app never creates any here.
fn copy_tree(from: &Path, to: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(to)?;
    for entry in std::fs::read_dir(from)? {
        let entry = entry?;
        let kind = entry.file_type()?;
        let target = to.join(entry.file_name());
        if kind.is_dir() {
            copy_tree(&entry.path(), &target)?;
        } else if kind.is_file() {
            let copied = std::fs::copy(entry.path(), &target)?;
            if copied != entry.metadata()?.len() {
                return Err(std::io::Error::other(format!("{} was not copied whole", entry.path().display())));
            }
        }
    }
    Ok(())
}

/// Where every saved server keeps its data: one folder per account id, each
/// holding that account's cache database and folders of fetched files — see
/// `crate::account`.
pub(crate) fn accounts_dir() -> PathBuf {
    if let Some(error) = &data_dir().1 {
        static LOGGED: std::sync::Once = std::sync::Once::new();
        LOGGED.call_once(|| log("cache", &format!("could not move the data folder, staying in the old one: {error}")));
    }
    let dir = app_data_dir().join("accounts");
    make_private(&dir);
    dir
}

/// What a single account left directly in the data folder, from before
/// several servers could be saved: the cache database (with its write-ahead
/// log) and the folders of files fetched with it.
const SINGLE_ACCOUNT_ITEMS: &[&str] = &[
    "cache.sqlite3",
    "cache.sqlite3-wal",
    "cache.sqlite3-shm",
    "cache.sqlite3.damaged",
    "files",
    "file-previews",
    "avatars",
    "emoji",
    "link-previews",
];

/// Moves what a single account left in the data folder into `account_dir`,
/// the first account opened after updating — which is the account the app
/// carried over from that time, since it opens it before any other. Nothing
/// is fetched again, and the messages written but not sent yet are still
/// there to be sent. Only when `account_dir` does not exist yet and no other
/// account has a folder, so it happens once. `claim_for_account` still
/// empties the cache at sign-in if it turns out to be another user's.
/// Best effort: whatever cannot be moved stays where it is and the account
/// starts from an empty cache.
pub(crate) fn adopt_single_account_data(account_dir: &Path) {
    adopt_single_account_data_from(&app_data_dir(), account_dir);
}

fn adopt_single_account_data_from(data_dir: &Path, account_dir: &Path) {
    if account_dir.exists() || !data_dir.join("cache.sqlite3").exists() {
        return;
    }
    let other_accounts = account_dir
        .parent()
        .and_then(|accounts| std::fs::read_dir(accounts).ok())
        .is_some_and(|mut entries| entries.any(|e| e.is_ok_and(|e| e.path().is_dir())));
    if other_accounts {
        return;
    }
    if std::fs::create_dir_all(account_dir).is_err() {
        return;
    }
    for item in SINGLE_ACCOUNT_ITEMS {
        let from = data_dir.join(item);
        if from.exists() {
            if let Err(e) = std::fs::rename(&from, account_dir.join(item)) {
                log("cache", &format!("could not move {item} into the first server's folder: {e}"));
            }
        }
    }
    log("cache", "moved the cache into the first server's folder");
}

/// Where a newer Almatter installer waits, once downloaded and checked, for
/// the user to say "restart to update" — see `crate::updates`. Not one of
/// the account folders: it belongs to the app, not to whoever is signed in.
pub fn update_download_dir() -> PathBuf {
    app_data_dir().join("updates")
}

/// Same folder as the cache database — a plain-text diagnostic log for
/// things that would otherwise fail silently in the background (the
/// WebSocket connection, most notably), since this core has no console to
/// print to once running inside the WinExe app.
pub fn log_path() -> PathBuf {
    app_data_dir().join("core.log")
}

/// How large `core.log` may get before the old half is rotated away. Nothing
/// ever shortened this file, so it grew for as long as the app was installed.
/// One previous generation is kept, so a failure is still readable after the
/// rotation that happens to follow it.
const MAX_LOG_BYTES: u64 = 256 * 1024;

/// Best-effort append of one timestamped line — logging must never itself
/// cause a failure, so any error writing it is simply swallowed.
pub fn log(source: &str, message: &str) {
    use std::io::Write;
    // Unit tests share the real app's log path; their made-up failures
    // ("mention detected in channel c1") would read as real ones there.
    if cfg!(test) {
        return;
    }
    let now = chrono::Utc::now().to_rfc3339();
    let path = log_path();
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    if std::fs::metadata(&path).is_ok_and(|m| m.len() > MAX_LOG_BYTES) {
        let _ = std::fs::rename(&path, path.with_extension("log.1"));
    }
    if let Ok(mut file) = std::fs::OpenOptions::new().create(true).append(true).open(&path) {
        let _ = writeln!(file, "[{now}] {source}: {message}");
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::AuthenticatedUser;

    /// An empty folder of its own, under a name unique to one test.
    fn empty_test_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("almatter-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// The cache a single account left in the data folder, before several
    /// servers could be saved, goes to the first account opened — once, and
    /// never to a second one.
    #[test]
    fn the_single_account_cache_moves_into_the_first_account_only() {
        let data = empty_test_dir("adopt");
        std::fs::write(data.join("cache.sqlite3"), b"old cache").unwrap();
        std::fs::create_dir_all(data.join("avatars")).unwrap();
        std::fs::write(data.join("avatars").join("u1"), b"face").unwrap();
        std::fs::create_dir_all(data.join("updates")).unwrap();
        let accounts = data.join("accounts");

        adopt_single_account_data_from(&data, &accounts.join("first"));
        assert_eq!(std::fs::read(accounts.join("first").join("cache.sqlite3")).unwrap(), b"old cache");
        assert!(accounts.join("first").join("avatars").join("u1").exists());
        assert!(!data.join("cache.sqlite3").exists() && !data.join("avatars").exists());
        assert!(data.join("updates").exists(), "the app's own folders stay where they are");

        // Another account's cache left behind somehow: a second account must
        // not take it.
        std::fs::write(data.join("cache.sqlite3"), b"stray").unwrap();
        adopt_single_account_data_from(&data, &accounts.join("second"));
        assert!(!accounts.join("second").exists());
        assert!(data.join("cache.sqlite3").exists());
        let _ = std::fs::remove_dir_all(&data);
    }

    #[test]
    fn a_damaged_cache_file_is_set_aside_and_replaced() {
        let dir = empty_test_dir("damaged-cache");
        let path = dir.join("cache.sqlite3");
        // What a torn write leaves behind: something, but not a database.
        std::fs::write(&path, vec![0xA5u8; 8192]).unwrap();
        assert!(Database::open(&path.to_string_lossy()).is_err(), "the test file must really be unreadable");

        let db = Database::open_or_replace(&path).expect("a damaged cache must not keep the app from starting");
        db.upsert_team(&Team { id: "t1".into(), name: "t".into(), display_name: "T".into() }).unwrap();
        assert_eq!(db.cached_teams().unwrap().len(), 1, "the new cache must be usable");
        drop(db);

        assert_eq!(std::fs::read(dir.join("cache.sqlite3.damaged")).unwrap(), vec![0xA5u8; 8192], "the damaged file is kept aside");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A damaged file set aside is dated that day, not by its last write:
    /// an old cache that breaks must not be deleted at the very next start.
    #[test]
    fn a_damaged_cache_set_aside_is_dated_the_day_it_was() {
        let dir = empty_test_dir("damaged-dated");
        let path = dir.join("cache.sqlite3");
        std::fs::write(&path, vec![0xA5u8; 8192]).unwrap();
        let long_ago = std::time::SystemTime::now() - std::time::Duration::from_secs(60 * 24 * 60 * 60);
        std::fs::File::options().write(true).open(&path).unwrap().set_modified(long_ago).unwrap();

        drop(Database::open_or_replace(&path).unwrap());
        drop(Database::open_or_replace(&path).unwrap());

        assert!(dir.join("cache.sqlite3.damaged").exists(), "kept through the next start");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Kept a week, then deleted at the next start: past that it is only a
    /// copy of private messages on the disk.
    #[test]
    fn a_damaged_cache_is_deleted_after_a_week() {
        let dir = empty_test_dir("damaged-forgotten");
        let path = dir.join("cache.sqlite3");
        let set_aside = std::time::SystemTime::now();
        for name in ["cache.sqlite3.damaged", "cache.sqlite3.damaged-wal"] {
            std::fs::write(dir.join(name), b"old").unwrap();
            std::fs::File::options().write(true).open(dir.join(name)).unwrap().set_modified(set_aside).unwrap();
        }
        let day = std::time::Duration::from_secs(24 * 60 * 60);

        forget_old_damaged(&path, set_aside + 6 * day);
        assert!(dir.join("cache.sqlite3.damaged").exists(), "kept within the week");
        assert!(dir.join("cache.sqlite3.damaged-wal").exists());

        forget_old_damaged(&path, set_aside + 8 * day);
        assert!(!dir.join("cache.sqlite3.damaged").exists(), "deleted after it");
        assert!(!dir.join("cache.sqlite3.damaged-wal").exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A cache found damaged while the app runs is replaced on the spot,
    /// keeping the unsent messages and whose cache it is, and the UI is told.
    #[test]
    fn a_cache_damaged_during_a_session_is_replaced_and_keeps_unsent_messages() {
        let dir = empty_test_dir("damaged-mid-session");
        let path = dir.join("cache.sqlite3");
        let account: &'static crate::account::Account =
            Box::leak(Box::new(crate::account::Account::with_database(Database::open(&path.to_string_lossy()).unwrap())));
        let db = &account.db;
        {
            let cache = lock(db);
            cache.claim_for_account("https://chat.example.com|u1").unwrap();
            cache.upsert_team(&Team { id: "t1".into(), name: "t".into(), display_name: "T".into() }).unwrap();
            crate::sync::SyncEngine::new(&cache).enqueue_outbox_message("l1", "c1", Some("r1"), "pas encore parti", 1000).unwrap();
        }

        assert!(!account.recover_if_damaged(), "nothing noted, nothing replaced");
        // Any other failure (a busy file, a full disk) is not damage.
        account.note_error(&rusqlite::Error::SqliteFailure(rusqlite::ffi::Error::new(rusqlite::ffi::SQLITE_BUSY), None));
        assert!(!account.recover_if_damaged());
        assert_eq!(lock(db).cached_teams().unwrap().len(), 1, "a healthy cache stays as it is");

        let resets_before = account.cache_resets();
        account.note_error(&rusqlite::Error::SqliteFailure(rusqlite::ffi::Error::new(rusqlite::ffi::SQLITE_CORRUPT), None));
        assert!(account.recover_if_damaged());
        assert!(account.cache_resets() > resets_before, "the UI must learn that the cache is empty again");

        let cache = lock(db);
        assert!(cache.cached_teams().unwrap().is_empty(), "a new, empty cache");
        let pending = crate::sync::SyncEngine::new(&cache).pending_messages().unwrap();
        assert_eq!(pending.len(), 1, "the unsent message is carried over");
        assert_eq!((pending[0].local_id.as_str(), pending[0].root_id.as_deref(), pending[0].message.as_str()), ("l1", Some("r1"), "pas encore parti"));
        assert!(!cache.claim_for_account("https://chat.example.com|u1").unwrap(), "still this account's cache: nothing emptied");
        assert!(dir.join("cache.sqlite3.damaged").exists(), "the damaged file is kept aside");
        drop(cache);
        assert!(!account.recover_if_damaged(), "replaced once, not on every call after");
    }

    /// Unsent messages are read out of a damaged file at startup too, when
    /// SQLite still lets that part of it be read.
    #[test]
    fn unsent_messages_survive_a_cache_replaced_at_startup() {
        let dir = empty_test_dir("salvage-at-startup");
        let path = dir.join("cache.sqlite3");
        {
            let cache = Database::open(&path.to_string_lossy()).unwrap();
            crate::sync::SyncEngine::new(&cache).enqueue_outbox_message("l1", "c1", None, "bonjour", 1000).unwrap();
        }
        let salvage = Salvage::read(&Connection::open(&path).unwrap());
        assert_eq!(salvage.outbox.len(), 1);

        let fresh = Database::open_in_memory().unwrap();
        fresh.restore(&salvage);
        assert_eq!(crate::sync::SyncEngine::new(&fresh).pending_count().unwrap(), 1);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_healthy_cache_file_is_kept() {
        let dir = empty_test_dir("healthy-cache");
        let path = dir.join("cache.sqlite3");
        {
            let db = Database::open(&path.to_string_lossy()).unwrap();
            db.upsert_team(&Team { id: "t1".into(), name: "t".into(), display_name: "T".into() }).unwrap();
        }
        let db = Database::open_or_replace(&path).unwrap();
        assert_eq!(db.cached_teams().unwrap().len(), 1);
        assert!(!dir.join("cache.sqlite3.damaged").exists());
        drop(db);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Another account on the machine must not be able to open the folder
    /// holding the cached messages, whatever the umask made it.
    #[cfg(unix)]
    #[test]
    fn make_private_closes_the_folder_to_other_accounts() {
        use std::os::unix::fs::PermissionsExt;
        let dir = empty_test_dir("private").join("data");
        make_private(&dir);
        assert_eq!(std::fs::metadata(&dir).unwrap().permissions().mode() & 0o777, 0o700);
        // An existing folder left wide open by an earlier version is closed too.
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o755)).unwrap();
        make_private(&dir);
        assert_eq!(std::fs::metadata(&dir).unwrap().permissions().mode() & 0o777, 0o700);
    }

    /// Guards the old location above all: if a library update ever moved it,
    /// `settle_data_dir` would find nothing to bring over and users would
    /// silently start again from an empty cache, unsent messages lost.
    #[cfg(windows)]
    #[test]
    fn the_data_folders_are_the_expected_windows_ones() {
        let dirs = directories::ProjectDirs::from("com", "Almatter", "Almatter").unwrap();
        assert!(dirs.data_dir().ends_with(r"AppData\Roaming\Almatter\Almatter\data"), "{:?}", dirs.data_dir());
        assert!(dirs.data_local_dir().ends_with(r"AppData\Local\Almatter\Almatter\data"), "{:?}", dirs.data_local_dir());
    }

    #[test]
    fn the_data_folder_moves_with_unsent_messages_and_files() {
        let root = empty_test_dir("move-test");
        let old = root.join("Roaming").join("Almatter").join("Almatter").join("data");
        let new = root.join("Local").join("Almatter").join("Almatter").join("data");
        std::fs::create_dir_all(old.join("emoji")).unwrap();
        std::fs::write(old.join("emoji").join("e1"), b"image").unwrap();
        {
            let db = Database::open(&old.join("cache.sqlite3").to_string_lossy()).unwrap();
            crate::sync::SyncEngine::new(&db).enqueue_outbox_message("l1", "c1", None, "pas encore parti", 1000).unwrap();
        }

        let (dir, error) = settle_data_dir(&old, &new);

        assert_eq!(dir, new);
        assert!(error.is_none());
        assert_eq!(std::fs::read(new.join("emoji").join("e1")).unwrap(), b"image");
        let db = Database::open(&new.join("cache.sqlite3").to_string_lossy()).unwrap();
        assert_eq!(crate::sync::SyncEngine::new(&db).pending_count().unwrap(), 1);
        assert!(!root.join("Roaming").join("Almatter").exists(), "the emptied parents go too");
        assert!(root.join("Roaming").exists(), "but nothing above them");
    }

    #[test]
    fn a_data_folder_that_cannot_move_stays_in_use_untouched() {
        let root = empty_test_dir("no-move-test");
        let old = root.join("old");
        std::fs::create_dir_all(&old).unwrap();
        std::fs::write(old.join("cache.sqlite3"), b"db").unwrap();
        // A file where the new folder's parent should be: the move can't happen.
        std::fs::write(root.join("blocked"), b"").unwrap();
        let new = root.join("blocked").join("data");

        let (dir, error) = settle_data_dir(&old, &new);

        assert_eq!(dir, old);
        assert!(error.is_some());
        assert_eq!(std::fs::read(old.join("cache.sqlite3")).unwrap(), b"db");
    }

    /// The cross-drive path, run on one drive: `copy_data_dir` is what a
    /// failed rename falls back to.
    #[test]
    fn a_data_folder_copied_across_drives_keeps_unsent_messages_and_leaves_nothing_behind() {
        let root = empty_test_dir("copy-test");
        let old = root.join("Roaming").join("Almatter").join("Almatter").join("data");
        let new = root.join("Local").join("Almatter").join("Almatter").join("data");
        std::fs::create_dir_all(old.join("files").join("f1")).unwrap();
        std::fs::write(old.join("files").join("f1").join("report.pdf"), b"attachment").unwrap();
        {
            let db = Database::open(&old.join("cache.sqlite3").to_string_lossy()).unwrap();
            crate::sync::SyncEngine::new(&db).enqueue_outbox_message("l1", "c1", None, "pas encore parti", 1000).unwrap();
        }
        std::fs::create_dir_all(new.parent().unwrap()).unwrap();

        copy_data_dir(&old, &new).unwrap();

        assert_eq!(std::fs::read(new.join("files").join("f1").join("report.pdf")).unwrap(), b"attachment");
        let db = Database::open(&new.join("cache.sqlite3").to_string_lossy()).unwrap();
        assert_eq!(crate::sync::SyncEngine::new(&db).pending_count().unwrap(), 1);
        assert!(!root.join("Roaming").join("Almatter").exists(), "the old folder and its parents are gone");
        let leftovers: Vec<_> = std::fs::read_dir(new.parent().unwrap()).unwrap().flatten().map(|e| e.file_name()).collect();
        assert_eq!(leftovers, vec![std::ffi::OsString::from("data")], "no temporary folder left");
    }

    /// An Almatter still running on the old folder holds its database open
    /// for writing: the copy must refuse rather than carry off a cache that
    /// is still changing.
    #[cfg(windows)]
    #[test]
    fn a_data_folder_in_use_is_not_copied() {
        let root = empty_test_dir("copy-in-use-test");
        let (old, new) = (root.join("old"), root.join("new"));
        std::fs::create_dir_all(&old).unwrap();
        let db = Database::open(&old.join("cache.sqlite3").to_string_lossy()).unwrap();

        assert!(copy_data_dir(&old, &new).is_err());
        assert!(!new.exists());
        assert!(old.join("cache.sqlite3").exists());
        drop(db);
    }

    #[test]
    fn a_marked_leftover_old_folder_is_deleted_on_a_later_run() {
        let root = empty_test_dir("leftover-test");
        let (old, new) = (root.join("old"), root.join("new"));
        std::fs::create_dir_all(old.join("avatars")).unwrap();
        std::fs::write(old.join("avatars").join("u1"), b"x").unwrap();
        std::fs::write(old.join(MOVED_MARKER), b"").unwrap();
        std::fs::create_dir_all(&new).unwrap();

        assert_eq!(settle_data_dir(&old, &new).0, new);
        assert!(!old.exists());
    }

    #[test]
    fn a_settled_data_folder_is_left_alone() {
        let root = empty_test_dir("settled-test");
        let (old, new) = (root.join("old"), root.join("new"));
        std::fs::create_dir_all(&old).unwrap();
        std::fs::create_dir_all(&new).unwrap();
        std::fs::write(old.join("left-behind"), b"x").unwrap();

        assert_eq!(settle_data_dir(&old, &new).0, new);
        assert!(old.join("left-behind").exists(), "an existing new folder wins, the old one isn't merged in");

        // First install: nothing to move, and nothing created yet either.
        let (fresh_old, fresh_new) = (root.join("no-old"), root.join("no-new"));
        assert_eq!(settle_data_dir(&fresh_old, &fresh_new).0, fresh_new);
        assert!(!fresh_new.exists());

        // Linux and macOS: one folder for both, so nothing to do.
        assert_eq!(settle_data_dir(&old, &old).0, old);
        assert!(old.exists());
    }

    #[test]
    fn opens_a_real_file_and_initializes_schema() {
        let dir = std::env::temp_dir().join(format!("almatter-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("cache.sqlite3");
        let db = Database::open(&path.to_string_lossy())
            .unwrap_or_else(|e| panic!("real-file db should open and init schema: {e}"));
        let count: i64 = db
            .connection()
            .query_row(
                "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='outbox'",
                [],
                |row| row.get(0),
            )
            .expect("query should succeed");
        assert_eq!(count, 1);
    }

    #[test]
    fn opens_and_initializes_schema() {
        let db = Database::open_in_memory().expect("in-memory db should open");
        let count: i64 = db
            .connection()
            .query_row(
                "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='outbox'",
                [],
                |row| row.get(0),
            )
            .expect("query should succeed");
        assert_eq!(count, 1);
    }

    #[test]
    fn round_trips_a_team_through_the_cache() {
        let db = Database::open_in_memory().unwrap();
        let team = Team { id: "t1".into(), name: "acme".into(), display_name: "Acme Corp".into() };
        db.upsert_team(&team).unwrap();

        let cached = db.cached_teams().unwrap();
        assert_eq!(cached.len(), 1);
        assert_eq!(cached[0].display_name, "Acme Corp");
    }

    #[test]
    fn upserting_a_team_twice_updates_rather_than_duplicates() {
        let db = Database::open_in_memory().unwrap();
        let mut team = Team { id: "t1".into(), name: "acme".into(), display_name: "Acme Corp".into() };
        db.upsert_team(&team).unwrap();
        team.display_name = "Acme Corp (renamed)".into();
        db.upsert_team(&team).unwrap();

        let cached = db.cached_teams().unwrap();
        assert_eq!(cached.len(), 1);
        assert_eq!(cached[0].display_name, "Acme Corp (renamed)");
    }

    #[test]
    fn round_trips_channels_scoped_to_a_team() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        db.upsert_channel(&Channel {
            id: "c1".into(),
            team_id: "t1".into(),
            name: "general".into(),
            display_name: "General".into(),
            channel_type: ChannelType::Public,
            total_msg_count: 42,
            last_post_at: 5000,
            msg_count: 30,
            mention_count: 2,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();

        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached.len(), 1);
        assert_eq!(cached[0].channel_type, ChannelType::Public);
        assert_eq!(cached[0].total_msg_count, 42);
        assert_eq!(cached[0].last_post_at, 5000);
        assert_eq!(cached[0].msg_count, 30);
        assert_eq!(cached[0].mention_count, 2);
    }

    #[test]
    fn cached_channels_for_team_also_returns_direct_messages() {
        // Mattermost sends DM/GM channels with an empty team_id — they
        // aren't scoped to any particular team — so a cache-only read for a
        // specific team must still include them, or the DM list would
        // disappear the moment something reads from the cache instead of
        // the network (which fetches the whole per-team channel list as one
        // batch and doesn't care about each channel's own team_id).
        let db = Database::open_in_memory().unwrap();
        db.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        db.upsert_channel(&Channel {
            id: "c1".into(),
            team_id: "t1".into(),
            name: "general".into(),
            display_name: "General".into(),
            channel_type: ChannelType::Public,
            total_msg_count: 1,
            last_post_at: 1000,
            msg_count: 1,
            mention_count: 0,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();
        db.upsert_channel(&Channel {
            id: "dm1".into(),
            team_id: "".into(),
            name: "u1__u2".into(),
            display_name: "".into(),
            channel_type: ChannelType::Direct,
            total_msg_count: 3,
            last_post_at: 2000,
            msg_count: 2,
            mention_count: 1,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();

        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached.len(), 2);
        assert!(cached.iter().any(|c| c.id == "dm1"));
    }

    /// Every table of the schema is emptied for another account — a table
    /// added later and forgotten in ACCOUNT_TABLES fails here.
    #[test]
    fn account_tables_cover_the_whole_schema() {
        let db = Database::open_in_memory().unwrap();
        let mut stmt = db
            .connection()
            .prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'posts_fts%'")
            .unwrap();
        let tables: Vec<String> = stmt.query_map([], |row| row.get(0)).unwrap().map(Result::unwrap).collect();
        for table in &tables {
            assert!(ACCOUNT_TABLES.contains(&table.as_str()), "table {table} is not emptied for another account");
        }
    }

    #[test]
    fn the_same_account_keeps_its_cache_and_queued_messages() {
        let db = Database::open_in_memory().unwrap();
        assert!(!db.claim_for_account("https://chat.example.com|u1").unwrap(), "a first claim empties nothing");
        db.upsert_post(&pinned_fixture("p1", "c1", 1000, false)).unwrap();
        crate::sync::SyncEngine::new(&db).enqueue_outbox_message("l1", "c1", None, "pas encore parti", 1000).unwrap();

        assert!(!db.claim_for_account("https://chat.example.com|u1").unwrap());
        assert_eq!(db.cached_posts_for_channel("c1").unwrap().len(), 1);
        assert_eq!(crate::sync::SyncEngine::new(&db).pending_count().unwrap(), 1);
    }

    #[test]
    fn another_account_finds_nothing_of_the_previous_one() {
        let dir = std::env::temp_dir().join(format!("almatter-account-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("cache.sqlite3");
        let db = Database::open(&path.to_string_lossy()).unwrap();

        db.claim_for_account("https://chat.example.com|u1").unwrap();
        let mut post = pinned_fixture("p1", "c1", 1000, false);
        post.message = "marqueur-confidentiel-7f3a".into();
        db.upsert_post(&post).unwrap();
        crate::sync::SyncEngine::new(&db).enqueue_outbox_message("l1", "c1", None, "marqueur-confidentiel-7f3a", 1000).unwrap();

        let marker = b"marqueur-confidentiel-7f3a";
        let on_disk = |file: &std::path::Path| {
            std::fs::read(file).is_ok_and(|bytes| bytes.windows(marker.len()).any(|w| w == marker))
        };
        assert!(
            on_disk(&path) || on_disk(&path.with_extension("sqlite3-wal")),
            "the check below must be able to see the text at all"
        );

        assert!(db.claim_for_account("https://chat.example.com|u2").unwrap(), "another user empties the cache");
        assert!(db.cached_posts_for_channel("c1").unwrap().is_empty());
        assert!(db.search_posts("marqueur", 10).unwrap().is_empty(), "the offline search finds nothing either");
        assert_eq!(crate::sync::SyncEngine::new(&db).pending_count().unwrap(), 0, "nothing left to send under u2's name");

        // Not just out of the tables: out of the file and its log.
        for file in [path.clone(), path.with_extension("sqlite3-wal")] {
            assert!(!on_disk(&file), "{} still holds the text", file.display());
        }

        // Another server is another account too.
        assert!(db.claim_for_account("https://autre.example.com|u2").unwrap());
        drop(db);
        let _ = std::fs::remove_dir_all(&dir);
    }

    fn pinned_fixture(id: &str, channel_id: &str, create_at: i64, is_pinned: bool) -> Post {
        Post {
            id: id.into(),
            channel_id: channel_id.into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at,
            reply_count: 0,
            edit_at: 0,
            is_pinned,
            metadata: Default::default(),
        }
    }

    #[test]
    fn cached_pinned_posts_returns_only_pinned_newest_first() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&pinned_fixture("old", "c1", 1000, true)).unwrap();
        db.upsert_post(&pinned_fixture("plain", "c1", 2000, false)).unwrap();
        db.upsert_post(&pinned_fixture("new", "c1", 3000, true)).unwrap();
        db.upsert_post(&pinned_fixture("elsewhere", "c2", 4000, true)).unwrap();

        let pinned = db.cached_pinned_posts("c1").unwrap();
        let ids: Vec<&str> = pinned.iter().map(|p| p.id.as_str()).collect();
        assert_eq!(ids, vec!["new", "old"], "newest first, this channel only");
    }

    #[test]
    fn upsert_post_carries_the_pinned_flag_both_ways() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&pinned_fixture("p1", "c1", 1000, false)).unwrap();
        assert_eq!(db.cached_pinned_posts("c1").unwrap().len(), 0);

        db.upsert_post(&pinned_fixture("p1", "c1", 1000, true)).unwrap();
        assert_eq!(db.cached_pinned_posts("c1").unwrap().len(), 1);

        // An unpin arriving as a refetched post has to clear the flag again —
        // ON CONFLICT DO UPDATE must actually list is_pinned, or the post
        // would stay pinned locally for good.
        db.upsert_post(&pinned_fixture("p1", "c1", 1000, false)).unwrap();
        assert_eq!(db.cached_pinned_posts("c1").unwrap().len(), 0);
    }

    #[test]
    fn refetching_the_pinned_list_unpins_by_omission() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&pinned_fixture("kept", "c1", 1000, true)).unwrap();
        db.upsert_post(&pinned_fixture("dropped", "c1", 2000, true)).unwrap();
        db.upsert_post(&pinned_fixture("other_channel", "c2", 3000, true)).unwrap();

        // What the dispatcher does when the server answers with the pinned
        // list: clear the channel's flags, then lay the answer down over it.
        db.clear_pinned_for_channel("c1").unwrap();
        db.upsert_post(&pinned_fixture("kept", "c1", 1000, true)).unwrap();

        let ids: Vec<String> = db.cached_pinned_posts("c1").unwrap().into_iter().map(|p| p.id).collect();
        assert_eq!(ids, vec!["kept".to_string()], "a post missing from the answer loses its pin");

        // The clear is scoped to one channel — another channel's pins survive.
        assert_eq!(db.cached_pinned_posts("c2").unwrap().len(), 1);

        // And the post itself is still there, just no longer pinned.
        assert!(db.cached_posts_for_channel("c1").unwrap().iter().any(|p| p.id == "dropped"));
    }

    #[test]
    fn channel_revision_moves_when_a_post_is_pinned() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&pinned_fixture("p1", "c1", 1000, false)).unwrap();
        let before = db.channel_revision("c1").unwrap();

        // Pinning changes neither create_at nor edit_at, so without its own
        // term in the fingerprint the poll would never notice.
        db.upsert_post(&pinned_fixture("p1", "c1", 1000, true)).unwrap();
        let after = db.channel_revision("c1").unwrap();

        assert_eq!(before.posts, after.posts);
        assert_eq!(before.last_create_at, after.last_create_at);
        assert_eq!(before.last_edit_at, after.last_edit_at);
        assert_ne!(before.pinned, after.pinned, "the pinned count is what moves");
    }

    #[test]
    fn round_trips_posts_in_creation_order() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        db.upsert_channel(&Channel {
            id: "c1".into(),
            team_id: "t1".into(),
            name: "general".into(),
            display_name: "General".into(),
            channel_type: ChannelType::Public,
            total_msg_count: 0,
            last_post_at: 0,
            msg_count: 0,
            mention_count: 0,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();
        db.upsert_user(&AuthenticatedUser {
            id: "u1".into(),
            username: "jdupont".into(),
            email: "".into(),
            nickname: "".into(),
            first_name: "".into(),
            last_name: "".into(),
        })
        .unwrap();
        db.upsert_post(&Post { id: "p2".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "second".into(), create_at: 2000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();
        db.upsert_post(&Post { id: "p1".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "first".into(), create_at: 1000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();

        let posts = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(posts.len(), 2);
        assert_eq!(posts[0].message, "first");
        assert_eq!(posts[1].message, "second");
    }

    #[test]
    fn cached_thread_posts_returns_root_and_replies_only() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&Post { id: "root".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "root".into(), create_at: 1000, reply_count: 1, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();
        db.upsert_post(&Post { id: "reply".into(), channel_id: "c1".into(), root_id: "root".into(), user_id: "u2".into(), message: "reply".into(), create_at: 2000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();
        db.upsert_post(&Post { id: "other".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "unrelated".into(), create_at: 3000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();

        let thread = db.cached_thread_posts("root").unwrap();
        assert_eq!(thread.len(), 2);
        assert_eq!(thread[0].id, "root");
        assert_eq!(thread[1].id, "reply");
    }

    #[test]
    fn search_posts_matches_by_word_prefix_newest_first_and_ignores_others() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&Post { id: "p1".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "let's grab coffee tomorrow".into(), create_at: 1000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();
        db.upsert_post(&Post { id: "p2".into(), channel_id: "c2".into(), root_id: "".into(), user_id: "u2".into(), message: "the coffee machine is broken".into(), create_at: 2000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();
        db.upsert_post(&Post { id: "p3".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "unrelated message".into(), create_at: 3000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();

        // A partial word ("coff") should still match via prefix search, and
        // results should come back newest first, across every channel.
        let results = db.search_posts("coff", 50).unwrap();
        assert_eq!(results.len(), 2);
        assert_eq!(results[0].id, "p2");
        assert_eq!(results[1].id, "p1");
    }

    #[test]
    fn search_posts_with_special_characters_does_not_error() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&Post { id: "p1".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "does C++ compile?".into(), create_at: 1000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();

        // Raw FTS5 syntax characters (unbalanced quote, operators) must not
        // turn a search into a MATCH syntax error.
        let results = db.search_posts("C++ \"unterminated", 50).unwrap();
        assert!(results.is_empty() || results[0].id == "p1");

        assert!(db.search_posts("   ", 50).unwrap().is_empty());
    }

    /// Unlike a mention, several reaction notifications can be pending for
    /// the same message — one per person, per emoji — and none may swallow
    /// another. Only an exact repeat (a redelivered event) is ignored.
    #[test]
    fn reaction_events_queue_one_per_person_and_emoji() {
        let db = Database::open_in_memory().unwrap();
        db.enqueue_reaction_event("p1", "c1", "u1", "+1", "ship it", 1000).unwrap();
        db.enqueue_reaction_event("p1", "c1", "u2", "+1", "ship it", 1100).unwrap();
        db.enqueue_reaction_event("p1", "c1", "u1", "tada", "ship it", 1200).unwrap();
        db.enqueue_reaction_event("p1", "c1", "u1", "+1", "ship it", 1300).unwrap();

        let events = db.drain_reaction_events().unwrap();
        assert_eq!(events.len(), 3);
        assert_eq!(events[0].user_id, "u1");
        assert_eq!(events[0].emoji_name, "+1");
        assert_eq!(events[0].message, "ship it");
        assert!(db.drain_reaction_events().unwrap().is_empty(), "a drain empties the queue");
    }

    #[test]
    fn cancelling_a_reaction_event_leaves_the_others_queued() {
        let db = Database::open_in_memory().unwrap();
        db.enqueue_reaction_event("p1", "c1", "u1", "+1", "ship it", 1000).unwrap();
        db.enqueue_reaction_event("p1", "c1", "u2", "+1", "ship it", 1100).unwrap();

        db.cancel_reaction_event("p1", "u1", "+1").unwrap();

        let events = db.drain_reaction_events().unwrap();
        assert_eq!(events.len(), 1);
        assert_eq!(events[0].user_id, "u2");
    }

    #[test]
    fn mention_events_queue_drain_and_ignore_redelivery() {
        let db = Database::open_in_memory().unwrap();
        db.enqueue_mention_event("p1", "c1", "u1", "hey @you", 1000, true).unwrap();
        db.enqueue_mention_event("p2", "c1", "u2", "@you again", 2000, false).unwrap();
        // A redelivered copy of an already-queued mention must not duplicate it.
        db.enqueue_mention_event("p1", "c1", "u1", "hey @you", 1000, true).unwrap();

        let events = db.drain_mention_events().unwrap();
        assert_eq!(events.len(), 2);
        assert_eq!(events[0].post_id, "p1");
        assert!(events[0].is_mention);
        assert_eq!(events[1].post_id, "p2");
        assert!(!events[1].is_mention);

        // A drain empties the queue.
        assert!(db.drain_mention_events().unwrap().is_empty());
    }

    #[test]
    fn typing_users_for_channel_expires_stale_entries_and_scopes_by_channel() {
        let db = Database::open_in_memory().unwrap();
        db.record_typing("c1", "u1", 1000).unwrap();
        db.record_typing("c1", "u2", 1000).unwrap();
        db.record_typing("c2", "u3", 1000).unwrap();

        // Both still fresh (TTL 5000ms, only 1000ms old).
        let mut typing = db.typing_users_for_channel("c1", 2000, 5000).unwrap();
        typing.sort();
        assert_eq!(typing, vec!["u1".to_string(), "u2".to_string()]);
        // Scoped to the channel — c2's typer doesn't leak into c1's list.
        assert_eq!(db.typing_users_for_channel("c2", 2000, 5000).unwrap(), vec!["u3".to_string()]);

        // A repeat typing event bumps the timestamp instead of duplicating the row.
        db.record_typing("c1", "u1", 9000).unwrap();
        assert_eq!(db.typing_users_for_channel("c1", 9000, 5000).unwrap(), vec!["u1".to_string()]);

        // Now far enough past both TTLs that everything's expired (and pruned).
        assert!(db.typing_users_for_channel("c1", 50_000, 5000).unwrap().is_empty());
        assert!(db.typing_users_for_channel("c2", 50_000, 5000).unwrap().is_empty());

        // clear_typing removes only that user in that channel.
        db.record_typing("c1", "u1", 60_000).unwrap();
        db.record_typing("c1", "u2", 60_000).unwrap();
        db.record_typing("c2", "u1", 60_000).unwrap();
        db.clear_typing("c1", "u1").unwrap();
        assert_eq!(db.typing_users_for_channel("c1", 60_000, 5000).unwrap(), vec!["u2".to_string()]);
        assert_eq!(db.typing_users_for_channel("c2", 60_000, 5000).unwrap(), vec!["u1".to_string()]);
    }

    #[test]
    fn reply_count_is_computed_live_from_whats_actually_cached() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&Post { id: "root".into(), channel_id: "c1".into(), root_id: "".into(), user_id: "u1".into(), message: "root".into(), create_at: 1000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();

        let before = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(before[0].reply_count, 0);

        // A reply arriving later (e.g. over the WebSocket) needs no separate
        // bookkeeping step — the next read just sees it.
        db.upsert_post(&Post { id: "reply".into(), channel_id: "c1".into(), root_id: "root".into(), user_id: "u2".into(), message: "reply".into(), create_at: 2000, reply_count: 0, edit_at: 0, is_pinned: false, metadata: Default::default() }).unwrap();

        let after = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(after.iter().find(|p| p.id == "root").unwrap().reply_count, 1);
    }

    #[test]
    fn edit_at_round_trips_and_updates_on_re_upsert() {
        let db = Database::open_in_memory().unwrap();
        let mut post = Post {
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
        };
        db.upsert_post(&post).unwrap();
        assert_eq!(db.cached_posts_for_channel("c1").unwrap()[0].edit_at, 0);

        // An edit re-upserts the same post with a new edit_at — the cached
        // copy must pick that up, not just the message text.
        post.message = "hello (edited)".into();
        post.edit_at = 5000;
        db.upsert_post(&post).unwrap();

        let cached = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(cached[0].message, "hello (edited)");
        assert_eq!(cached[0].edit_at, 5000);
    }

    #[test]
    fn embeds_round_trip_and_update_on_re_upsert() {
        use crate::models::{OpenGraphData, OpenGraphImage, PostEmbed, PostMetadata};

        let db = Database::open_in_memory().unwrap();
        let mut post = Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "check this out https://example.com".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: Default::default(),
        };
        db.upsert_post(&post).unwrap();
        assert!(db.cached_posts_for_channel("c1").unwrap()[0].metadata.embeds.is_empty());

        post.metadata = PostMetadata {
            embeds: vec![PostEmbed {
                embed_type: "opengraph".into(),
                url: "https://example.com".into(),
                data: Some(OpenGraphData {
                    title: "Example".into(),
                    description: "An example page".into(),
                    site_name: "Example.com".into(),
                    images: vec![OpenGraphImage { url: "https://example.com/img.png".into(), secure_url: "".into() }],
                    ..Default::default()
                }),
                image: None,
            }],
            ..Default::default()
        };
        db.upsert_post(&post).unwrap();

        let cached = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(cached[0].metadata.embeds.len(), 1);
        let embed = &cached[0].metadata.embeds[0];
        assert_eq!(embed.embed_type, "opengraph");
        let data = embed.data.as_ref().unwrap();
        assert_eq!(data.title, "Example");
        assert_eq!(data.images[0].url, "https://example.com/img.png");
    }

    #[test]
    fn an_edit_drops_the_preview_of_a_link_it_removed_and_keeps_the_rest() {
        use crate::models::{PostEmbed, PostMetadata};

        let db = Database::open_in_memory().unwrap();
        let embed = |url: &str| PostEmbed { embed_type: "opengraph".into(), url: url.into(), data: None, image: None };
        let post = Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "https://a.example/x and https://b.example/y".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: PostMetadata {
                embeds: vec![embed("https://a.example/x"), embed("https://b.example/y"), embed("")],
                ..Default::default()
            },
        };
        db.upsert_post(&post).unwrap();

        db.update_post_text("p1", "only https://b.example/y now", 2000, false).unwrap();

        let urls: Vec<String> = db.cached_posts_for_channel("c1").unwrap()[0]
            .metadata
            .embeds
            .iter()
            .map(|e| e.url.clone())
            .collect();
        assert_eq!(urls, vec!["https://b.example/y".to_string(), String::new()]);
    }

    #[test]
    fn reactions_and_files_round_trip_and_replace_in_full() {
        use crate::models::{FileInfo, PostMetadata, Reaction};

        let db = Database::open_in_memory().unwrap();
        let post = Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: PostMetadata {
                reactions: vec![
                    Reaction { user_id: "u1".into(), emoji_name: "+1".into() },
                    Reaction { user_id: "u2".into(), emoji_name: "+1".into() },
                ],
                files: vec![FileInfo {
                    id: "f1".into(),
                    name: "diagram.png".into(),
                    size: 2048,
                    width: 800,
                    height: 600,
                    has_preview_image: true,
                }],
                ..Default::default()
            },
        };
        db.upsert_post(&post).unwrap();

        let cached = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(cached[0].metadata.reactions.len(), 2);
        assert_eq!(cached[0].metadata.files.len(), 1);
        assert_eq!(cached[0].metadata.files[0].name, "diagram.png");
        // What a thumbnail's box is sized from has to survive the cache too.
        assert_eq!((cached[0].metadata.files[0].width, cached[0].metadata.files[0].height), (800, 600));
        assert!(cached[0].metadata.files[0].has_preview_image);

        // Re-upserting with fewer reactions/files must drop the old ones,
        // not just add to them.
        let mut updated = post.clone();
        updated.metadata.reactions = vec![Reaction { user_id: "u1".into(), emoji_name: "+1".into() }];
        updated.metadata.files = vec![];
        db.upsert_post(&updated).unwrap();

        let cached = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(cached[0].metadata.reactions.len(), 1);
        assert!(cached[0].metadata.files.is_empty());
    }

    /// Metadata is loaded for the whole batch in two queries and then
    /// redistributed by post id, so the failure mode to guard against is
    /// one post inheriting another's reactions or files — or a post with
    /// none quietly picking some up.
    #[test]
    fn batched_metadata_is_attached_to_the_right_post() {
        use crate::models::{FileInfo, PostMetadata, Reaction};

        let db = Database::open_in_memory().unwrap();
        let post = |id: &str, create_at: i64, metadata: PostMetadata| Post {
            id: id.into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata,
        };

        db.upsert_post(&post("p1", 1000, PostMetadata {
            reactions: vec![
                Reaction { user_id: "u1".into(), emoji_name: "+1".into() },
                Reaction { user_id: "u2".into(), emoji_name: "tada".into() },
            ],
            files: vec![FileInfo { id: "f1".into(), name: "one.png".into(), size: 1, ..Default::default() }],
            ..Default::default()
        })).unwrap();

        // Deliberately in the middle: it must stay empty.
        db.upsert_post(&post("p2", 2000, PostMetadata::default())).unwrap();

        db.upsert_post(&post("p3", 3000, PostMetadata {
            reactions: vec![Reaction { user_id: "u3".into(), emoji_name: "eyes".into() }],
            files: vec![
                FileInfo { id: "f2".into(), name: "two.png".into(), size: 2, ..Default::default() },
                FileInfo { id: "f3".into(), name: "three.png".into(), size: 3, ..Default::default() },
            ],
            ..Default::default()
        })).unwrap();

        let cached = db.cached_posts_for_channel("c1").unwrap();
        assert_eq!(cached.len(), 3);

        assert_eq!(cached[0].id, "p1");
        assert_eq!(cached[0].metadata.reactions.len(), 2);
        assert_eq!(cached[0].metadata.files.len(), 1);
        assert_eq!(cached[0].metadata.files[0].name, "one.png");

        assert_eq!(cached[1].id, "p2");
        assert!(cached[1].metadata.reactions.is_empty());
        assert!(cached[1].metadata.files.is_empty());

        assert_eq!(cached[2].id, "p3");
        assert_eq!(cached[2].metadata.reactions.len(), 1);
        assert_eq!(cached[2].metadata.reactions[0].emoji_name, "eyes");
        let mut names: Vec<&str> = cached[2].metadata.files.iter().map(|f| f.name.as_str()).collect();
        names.sort_unstable();
        assert_eq!(names, ["three.png", "two.png"]);
    }

    /// Pruning deletes cached history, so the risks are all about deleting
    /// the wrong thing: another channel's posts, or a reply whose root is
    /// still on screen.
    #[test]
    fn pruning_keeps_the_newest_and_spares_other_channels_and_live_threads() {
        let db = Database::open_in_memory().unwrap();
        let post = |id: &str, channel: &str, root: &str, create_at: i64| Post {
            id: id.into(),
            channel_id: channel.into(),
            root_id: root.into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: Default::default(),
        };

        // c1: five standalone posts, oldest first.
        for i in 1..=5 {
            db.upsert_post(&post(&format!("p{i}"), "c1", "", i as i64 * 100))
                .unwrap();
        }
        // An old reply hanging off the newest post — it must survive even
        // though its own create_at is ancient.
        db.upsert_post(&post("reply-old", "c1", "p5", 1)).unwrap();
        // Another channel, untouched by pruning c1.
        db.upsert_post(&post("other", "c2", "", 1)).unwrap();

        let removed = db.prune_channel_posts("c1", 2).unwrap();
        assert_eq!(removed, 3, "p1, p2 and p3 should go");

        let kept: Vec<String> = db
            .cached_posts_for_channel("c1")
            .unwrap()
            .into_iter()
            .map(|p| p.id)
            .collect();
        assert!(kept.contains(&"p4".to_string()));
        assert!(kept.contains(&"p5".to_string()));
        assert!(
            kept.contains(&"reply-old".to_string()),
            "a reply whose root survives must survive too, whatever its age"
        );
        assert!(!kept.contains(&"p1".to_string()));

        assert_eq!(db.cached_posts_for_channel("c2").unwrap().len(), 1, "another channel must be untouched");

        // Pruning a channel already under the limit changes nothing.
        assert_eq!(db.prune_channel_posts("c1", 1000).unwrap(), 0);
    }

    /// Live reactions depend entirely on the fingerprint noticing them: the
    /// posts themselves do not change when someone reacts, so without the
    /// reaction half the UI would cache the reaction and never repaint it.
    #[test]
    fn channel_revision_moves_when_a_reaction_is_added_or_removed() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&Post {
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
        })
        .unwrap();

        let before = db.channel_revision("c1").unwrap();

        db.add_cached_reaction("p1", "+1", "u2").unwrap();
        let after_add = db.channel_revision("c1").unwrap();
        assert_ne!(after_add, before, "an added reaction must move the fingerprint");

        db.remove_cached_reaction("p1", "+1", "u2").unwrap();
        let after_remove = db.channel_revision("c1").unwrap();
        assert_ne!(after_remove, after_add, "a removed reaction must move it too");

        // One added and one removed between two polls must not cancel out —
        // that is what the highest-rowid half of the fingerprint is for.
        db.add_cached_reaction("p1", "eyes", "u3").unwrap();
        let one_reaction = db.channel_revision("c1").unwrap();
        db.remove_cached_reaction("p1", "eyes", "u3").unwrap();
        db.add_cached_reaction("p1", "tada", "u4").unwrap();
        let still_one_reaction = db.channel_revision("c1").unwrap();
        assert_eq!(still_one_reaction.reactions, one_reaction.reactions, "same count, by construction");
        assert_ne!(still_one_reaction, one_reaction, "but the fingerprint must still differ");

        // A reaction on a post that was never cached is dropped rather than
        // left dangling for a future fetch of that post to inherit.
        db.add_cached_reaction("never-cached", "+1", "u2").unwrap();
        assert_eq!(db.channel_revision("c1").unwrap(), still_one_reaction);
    }

    /// The whole polling optimisation rests on this contract: the
    /// fingerprint must move whenever the channel's contents move, and stay
    /// put otherwise. A fingerprint that misses a change means a message
    /// that never appears.
    #[test]
    fn channel_revision_moves_on_add_edit_and_delete_and_is_otherwise_stable() {
        let db = Database::open_in_memory().unwrap();
        let post = |id: &str, create_at: i64, edit_at: i64| Post {
            id: id.into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at,
            reply_count: 0,
            edit_at,
            is_pinned: false,
            metadata: Default::default(),
        };

        let empty = db.channel_revision("c1").unwrap();
        assert_eq!(empty.posts, 0);
        assert_eq!(empty.reactions, 0);

        db.upsert_post(&post("p1", 1000, 0)).unwrap();
        let after_first = db.channel_revision("c1").unwrap();
        assert_ne!(after_first, empty, "a new post must move the fingerprint");

        // Reading again without touching anything must not move it — this is
        // what lets the poll skip the expensive read.
        assert_eq!(db.channel_revision("c1").unwrap(), after_first);

        db.upsert_post(&post("p2", 2000, 0)).unwrap();
        let after_second = db.channel_revision("c1").unwrap();
        assert_ne!(after_second, after_first);

        // An edit keeps the same id and create_at, so only edit_at can
        // reveal it. Without this the message stayed stale on screen.
        db.upsert_post(&post("p2", 2000, 2500)).unwrap();
        let after_edit = db.channel_revision("c1").unwrap();
        assert_ne!(after_edit, after_second, "an edit must move the fingerprint");

        db.delete_post("p2").unwrap();
        let after_delete = db.channel_revision("c1").unwrap();
        assert_ne!(after_delete, after_edit, "a deletion must move the fingerprint");

        // Another channel's traffic must not disturb this one.
        let mut other = post("p9", 9000, 0);
        other.channel_id = "c2".into();
        db.upsert_post(&other).unwrap();
        assert_eq!(db.channel_revision("c1").unwrap(), after_delete);
    }

    #[test]
    fn delete_post_removes_it_and_its_reactions_and_files() {
        use crate::models::{FileInfo, PostMetadata, Reaction};

        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: PostMetadata {
                reactions: vec![Reaction { user_id: "u1".into(), emoji_name: "+1".into() }],
                files: vec![FileInfo { id: "f1".into(), name: "diagram.png".into(), size: 2048, ..Default::default() }],
                ..Default::default()
            },
        })
        .unwrap();
        assert_eq!(db.cached_posts_for_channel("c1").unwrap().len(), 1);

        db.delete_post("p1").unwrap();

        assert!(db.cached_posts_for_channel("c1").unwrap().is_empty());
        let reactions_left: i64 = db
            .conn
            .query_row("SELECT COUNT(*) FROM reactions WHERE post_id = 'p1'", [], |row| row.get(0))
            .unwrap();
        let files_left: i64 = db
            .conn
            .query_row("SELECT COUNT(*) FROM files WHERE post_id = 'p1'", [], |row| row.get(0))
            .unwrap();
        assert_eq!(reactions_left, 0);
        assert_eq!(files_left, 0);
    }

    #[test]
    fn mark_channel_read_zeroes_out_the_unread_gap() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        db.upsert_channel(&Channel {
            id: "c1".into(),
            team_id: "t1".into(),
            name: "general".into(),
            display_name: "General".into(),
            channel_type: ChannelType::Public,
            total_msg_count: 42,
            last_post_at: 5000,
            msg_count: 10,
            mention_count: 3,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();

        db.mark_channel_read("c1").unwrap();

        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached[0].msg_count, 42);
        assert_eq!(cached[0].mention_count, 0);
    }

    #[test]
    fn set_channel_muted_toggles_the_cached_flag() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        db.upsert_channel(&Channel {
            id: "c1".into(),
            team_id: "t1".into(),
            name: "general".into(),
            display_name: "General".into(),
            channel_type: ChannelType::Public,
            total_msg_count: 0,
            last_post_at: 0,
            msg_count: 0,
            mention_count: 0,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();

        db.set_channel_muted("c1", true).unwrap();
        assert!(db.cached_channels_for_team("t1").unwrap()[0].is_muted);

        db.set_channel_muted("c1", false).unwrap();
        assert!(!db.cached_channels_for_team("t1").unwrap()[0].is_muted);
    }

    #[test]
    fn bump_channel_activity_widens_the_unread_gap_live() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        db.upsert_channel(&Channel {
            id: "c1".into(),
            team_id: "t1".into(),
            name: "general".into(),
            display_name: "General".into(),
            channel_type: ChannelType::Public,
            total_msg_count: 10,
            last_post_at: 5000,
            msg_count: 10,
            mention_count: 0,
            is_muted: false,
            header: String::new(),
        })
        .unwrap();

        db.bump_channel_activity("c1", 6000, false, false).unwrap();
        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached[0].total_msg_count, 11);
        assert_eq!(cached[0].msg_count, 10);
        assert_eq!(cached[0].mention_count, 0);
        assert_eq!(cached[0].last_post_at, 6000);

        db.bump_channel_activity("c1", 7000, false, true).unwrap();
        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached[0].total_msg_count, 12);
        assert_eq!(cached[0].mention_count, 1);
        assert_eq!(cached[0].last_post_at, 7000);

        // The user's own message moves the channel up without making it unread.
        db.bump_channel_activity("c1", 8000, true, false).unwrap();
        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached[0].total_msg_count - cached[0].msg_count, 2);
        assert_eq!(cached[0].last_post_at, 8000);

        // A late-arriving older post never moves the channel back in time.
        db.bump_channel_activity("c1", 1000, false, false).unwrap();
        assert_eq!(db.cached_channels_for_team("t1").unwrap()[0].last_post_at, 8000);

        // A channel not yet cached is reported, not an error.
        assert!(!db.bump_channel_activity("unknown-channel", 1000, false, true).unwrap());
    }

    #[test]
    fn favorite_channels_replace_wholesale_and_toggle_individually() {
        let db = Database::open_in_memory().unwrap();
        db.replace_favorite_channels(&["c1".into(), "c2".into()]).unwrap();
        assert_eq!(db.cached_favorite_channel_ids().unwrap().len(), 2);

        // A fresh fetch overwrites the whole set, not merges into it.
        db.replace_favorite_channels(&["c1".into()]).unwrap();
        assert_eq!(db.cached_favorite_channel_ids().unwrap(), vec!["c1".to_string()]);

        // The app's own toggle updates one row without needing a re-fetch.
        db.set_favorite_channel("c2", true).unwrap();
        let mut ids = db.cached_favorite_channel_ids().unwrap();
        ids.sort();
        assert_eq!(ids, vec!["c1".to_string(), "c2".to_string()]);

        db.set_favorite_channel("c1", false).unwrap();
        assert_eq!(db.cached_favorite_channel_ids().unwrap(), vec!["c2".to_string()]);
    }

    #[test]
    fn channel_aliases_replace_wholesale_rename_and_clear() {
        let db = Database::open_in_memory().unwrap();
        db.replace_channel_aliases(&[("c1".into(), "Un".into()), ("c2".into(), "Deux".into())])
            .unwrap();
        db.replace_channel_aliases(&[("c1".into(), "Un".into())]).unwrap();
        assert_eq!(db.cached_channel_aliases().unwrap(), vec![("c1".to_string(), "Un".to_string())]);

        db.set_channel_alias("c1", "Premier").unwrap();
        assert_eq!(db.cached_channel_aliases().unwrap(), vec![("c1".to_string(), "Premier".to_string())]);

        db.set_channel_alias("c1", "").unwrap();
        assert!(db.cached_channel_aliases().unwrap().is_empty());
    }

    #[test]
    fn channel_participants_replace_wholesale_and_scope_by_channel() {
        let db = Database::open_in_memory().unwrap();
        db.replace_channel_participants("gm1", &["u1".into(), "u2".into(), "u3".into()])
            .unwrap();
        db.replace_channel_participants("gm2", &["u4".into()]).unwrap();

        let mut gm1 = db.cached_channel_participants("gm1").unwrap();
        gm1.sort();
        assert_eq!(gm1, vec!["u1".to_string(), "u2".to_string(), "u3".to_string()]);
        assert_eq!(db.cached_channel_participants("gm2").unwrap(), vec!["u4".to_string()]);

        // A fresh fetch overwrites gm1's whole set, not merges into it.
        db.replace_channel_participants("gm1", &["u1".into()]).unwrap();
        assert_eq!(db.cached_channel_participants("gm1").unwrap(), vec!["u1".to_string()]);
        // Untouched.
        assert_eq!(db.cached_channel_participants("gm2").unwrap(), vec!["u4".to_string()]);
    }

    #[test]
    fn round_trips_custom_emoji() {
        use crate::models::CustomEmoji;

        let db = Database::open_in_memory().unwrap();
        db.upsert_custom_emoji(&CustomEmoji { id: "e1".into(), name: "party-parrot".into() }).unwrap();
        db.upsert_custom_emoji(&CustomEmoji { id: "e1".into(), name: "party-parrot-renamed".into() }).unwrap();

        let cached = db.cached_custom_emoji().unwrap();
        assert_eq!(cached.len(), 1);
        assert_eq!(cached[0].name, "party-parrot-renamed");
    }

    #[test]
    fn cached_user_resolves_display_name() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_user(&AuthenticatedUser {
            id: "u1".into(),
            username: "jdupont".into(),
            email: "".into(),
            nickname: "".into(),
            first_name: "Jean".into(),
            last_name: "Dupont".into(),
        })
        .unwrap();

        let user = db.cached_user("u1").unwrap().expect("user should be cached");
        assert_eq!(user.display_name(), "Jean Dupont");
        assert!(db.cached_user("missing").unwrap().is_none());
    }

    /// A panic while the lock is held poisons it, and the standard library
    /// then refuses every later lock. One failed request must not brick the
    /// cache for the rest of the session.
    #[test]
    fn a_lock_poisoned_by_a_panic_is_still_usable() {
        use std::panic::{catch_unwind, AssertUnwindSafe};

        let db = Mutex::new(Database::open_in_memory().unwrap());
        let outcome = catch_unwind(AssertUnwindSafe(|| {
            let _guard = db.lock().unwrap();
            panic!("a request panicked while holding the database");
        }));
        assert!(outcome.is_err());
        assert!(db.is_poisoned(), "the premise of this test");

        let cache = lock(&db);
        cache.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        assert_eq!(cache.cached_teams().unwrap().len(), 1);
    }

    /// A panic in the middle of a transaction used to leave it open, and every
    /// later `BEGIN` then failed: the cache silently stopped being written.
    #[test]
    fn a_panic_inside_a_transaction_rolls_it_back_and_leaves_the_connection_usable() {
        use std::panic::{catch_unwind, AssertUnwindSafe};

        let db = Database::open_in_memory().unwrap();
        let team = Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() };

        let outcome = catch_unwind(AssertUnwindSafe(|| {
            let _ = db.in_transaction(|| {
                db.upsert_team(&team)?;
                panic!("something went wrong half-way through a write");
                #[allow(unreachable_code)]
                Ok(())
            });
        }));
        assert!(outcome.is_err());
        assert!(db.cached_teams().unwrap().is_empty(), "what the interrupted write had done is rolled back");

        db.in_transaction(|| db.upsert_team(&team)).expect("a new transaction can start again");
        assert_eq!(db.cached_teams().unwrap().len(), 1);
    }

    #[test]
    fn a_transaction_that_fails_rolls_back_and_one_that_succeeds_commits() {
        let db = Database::open_in_memory().unwrap();
        let team = Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() };

        let failed: rusqlite::Result<()> = db.in_transaction(|| {
            db.upsert_team(&team)?;
            Err(rusqlite::Error::QueryReturnedNoRows)
        });
        assert!(failed.is_err());
        assert!(db.cached_teams().unwrap().is_empty());

        db.in_transaction(|| db.upsert_team(&team)).unwrap();
        assert_eq!(db.cached_teams().unwrap().len(), 1);
    }

    fn reply_fixture(id: &str, root_id: &str, create_at: i64) -> Post {
        Post { root_id: root_id.into(), ..pinned_fixture(id, "c1", create_at, false) }
    }

    /// A message deleted while the app wasn't listening must leave the cache
    /// when the channel is next fetched — but only what the page proves.
    #[test]
    fn a_message_missing_from_a_fetched_page_is_forgotten_within_the_span_it_covers() {
        let db = Database::open_in_memory().unwrap();
        for (id, at) in [
            ("older-than-the-page", 500),
            ("kept-1", 1_000),
            ("deleted", 2_000),
            ("kept-2", 3_000),
            ("just-arrived", 99_500),
            ("newest", 100_000),
            ("after-the-page", 200_000),
        ] {
            db.upsert_post(&pinned_fixture(id, "c1", at, false)).unwrap();
        }
        db.upsert_post(&pinned_fixture("other-channel", "c2", 2_000, false)).unwrap();

        // The server's page: three of the cached messages.
        let page = vec![
            pinned_fixture("newest", "c1", 100_000, false),
            pinned_fixture("kept-2", "c1", 3_000, false),
            pinned_fixture("kept-1", "c1", 1_000, false),
        ];
        assert_eq!(db.remove_posts_missing_from("c1", &page).unwrap(), 1);

        let mut ids: Vec<String> = db.cached_posts_for_channel("c1").unwrap().into_iter().map(|p| p.id).collect();
        ids.sort();
        assert_eq!(
            ids,
            vec!["after-the-page", "just-arrived", "kept-1", "kept-2", "newest", "older-than-the-page"],
            "only the message inside the span and absent from the page goes: nothing older, nothing in the last ten seconds, nothing newer"
        );
        assert_eq!(db.cached_posts_for_channel("c2").unwrap().len(), 1, "another channel is none of this page's business");
        assert_eq!(db.remove_posts_missing_from("c1", &[]).unwrap(), 0, "an empty page proves nothing");
    }

    /// A server whose channel page leaves replies out must not have every
    /// cached reply "deleted" each time the channel opens.
    #[test]
    fn replies_are_only_judged_by_a_page_that_carries_replies() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_post(&pinned_fixture("root", "c1", 1_000, false)).unwrap();
        db.upsert_post(&reply_fixture("reply-a", "root", 2_000)).unwrap();
        db.upsert_post(&pinned_fixture("newer-root", "c1", 3_000, false)).unwrap();
        db.upsert_post(&pinned_fixture("newest-root", "c1", 100_000, false)).unwrap();

        // A page of top-level posts only: the cached reply is not judged.
        let roots_only = vec![
            pinned_fixture("newest-root", "c1", 100_000, false),
            pinned_fixture("newer-root", "c1", 3_000, false),
            pinned_fixture("root", "c1", 1_000, false),
        ];
        assert_eq!(db.remove_posts_missing_from("c1", &roots_only).unwrap(), 0);
        assert_eq!(db.cached_posts_for_channel("c1").unwrap().len(), 4);

        // A page that carries a reply shows replies are part of it, so a
        // cached reply it does not list is gone.
        db.upsert_post(&reply_fixture("reply-b", "root", 2_500)).unwrap();
        let with_replies = vec![
            pinned_fixture("newest-root", "c1", 100_000, false),
            pinned_fixture("newer-root", "c1", 3_000, false),
            reply_fixture("reply-b", "root", 2_500),
            pinned_fixture("root", "c1", 1_000, false),
        ];
        assert_eq!(db.remove_posts_missing_from("c1", &with_replies).unwrap(), 1);
        let ids: Vec<String> = db.cached_posts_for_channel("c1").unwrap().into_iter().map(|p| p.id).collect();
        assert!(!ids.contains(&"reply-a".to_string()) && ids.contains(&"reply-b".to_string()), "{ids:?}");
    }

    fn channel_fixture(id: &str, team_id: &str, channel_type: ChannelType) -> Channel {
        Channel {
            id: id.into(),
            team_id: team_id.into(),
            name: id.into(),
            display_name: id.into(),
            channel_type,
            total_msg_count: 1,
            last_post_at: 1000,
            msg_count: 1,
            mention_count: 0,
            is_muted: false,
            header: String::new(),
        }
    }

    /// A channel the user left must leave the cache too, with its messages —
    /// otherwise the sidebar, which repaints from the cache, brings it back.
    /// Direct conversations (no team) are judged by the same list; another
    /// team's channels are none of this list's business.
    #[test]
    fn channels_the_server_no_longer_lists_are_dropped_with_their_messages() {
        let db = Database::open_in_memory().unwrap();
        db.upsert_channel(&channel_fixture("kept", "t1", ChannelType::Public)).unwrap();
        db.upsert_channel(&channel_fixture("left", "t1", ChannelType::Public)).unwrap();
        db.upsert_channel(&channel_fixture("dm-kept", "", ChannelType::Direct)).unwrap();
        db.upsert_channel(&channel_fixture("dm-gone", "", ChannelType::Direct)).unwrap();
        db.upsert_channel(&channel_fixture("elsewhere", "t2", ChannelType::Public)).unwrap();

        db.upsert_post(&pinned_fixture("in-left", "left", 1000, false)).unwrap();
        db.add_cached_reaction("in-left", "+1", "u2").unwrap();
        db.upsert_post(&pinned_fixture("in-kept", "kept", 1000, false)).unwrap();
        db.replace_channel_participants("dm-gone", &["u1".into()]).unwrap();

        let removed = db
            .remove_channels_not_in("t1", &["kept".to_string(), "dm-kept".to_string()])
            .unwrap();
        assert_eq!(removed, 2);

        let mut ids: Vec<String> = db.cached_channels_for_team("t1").unwrap().into_iter().map(|c| c.id).collect();
        ids.sort();
        assert_eq!(ids, vec!["dm-kept".to_string(), "kept".to_string()]);

        assert!(db.cached_posts_for_channel("left").unwrap().is_empty(), "its messages go with it");
        assert!(db.search_posts("hello", 10).unwrap().iter().all(|p| p.channel_id != "left"));
        let reactions_left: i64 = db
            .connection()
            .query_row("SELECT COUNT(*) FROM reactions WHERE post_id = 'in-left'", [], |row| row.get(0))
            .unwrap();
        assert_eq!(reactions_left, 0);
        assert!(db.cached_channel_participants("dm-gone").unwrap().is_empty());

        assert_eq!(db.cached_posts_for_channel("kept").unwrap().len(), 1, "a kept channel keeps its messages");
        let other_team: Vec<String> = db.cached_channels_for_team("t2").unwrap().into_iter().map(|c| c.id).collect();
        assert!(other_team.contains(&"elsewhere".to_string()), "another team's channel is untouched");
    }
}

#[cfg(test)]
mod bookmark_tests {
    use super::*;

    fn bookmark(id: &str, name: &str) -> ChannelBookmark {
        ChannelBookmark {
            id: id.to_owned(),
            channel_id: "c1".to_owned(),
            display_name: name.to_owned(),
            sort_order: 0,
            kind: "link".to_owned(),
            link_url: "https://example.com".to_owned(),
            emoji: String::new(),
            delete_at: 0,
            file: None,
        }
    }

    #[test]
    fn the_fingerprint_moves_only_when_the_bookmark_list_changes() {
        let db = Database::open_in_memory().unwrap();
        assert_eq!(db.channel_revision("c1").unwrap().bookmarks, 0, "none cached yet");

        assert!(db.replace_channel_bookmarks("c1", &[bookmark("b1", "Docs")]).unwrap());
        let first = db.channel_revision("c1").unwrap().bookmarks;
        assert_ne!(first, 0);

        assert!(!db.replace_channel_bookmarks("c1", &[bookmark("b1", "Docs")]).unwrap(), "same list");
        assert_eq!(db.channel_revision("c1").unwrap().bookmarks, first, "a refetch alone repaints nothing");

        assert!(db.replace_channel_bookmarks("c1", &[bookmark("b1", "Documentation")]).unwrap());
        let renamed = db.channel_revision("c1").unwrap().bookmarks;
        assert_ne!(renamed, first, "a rename is seen");

        // Another channel writing in between must not hand c1 a stamp it
        // already had once its own list changes again.
        db.replace_channel_bookmarks("c2", &[bookmark("b9", "Other")]).unwrap();
        assert!(db.replace_channel_bookmarks("c1", &[]).unwrap());
        let emptied = db.channel_revision("c1").unwrap().bookmarks;
        assert!(emptied != renamed && emptied != first, "a removal is seen");
        assert!(db.cached_channel_bookmarks("c1").unwrap().is_empty());
        assert_eq!(db.cached_channel_bookmarks("c2").unwrap()[0].display_name, "Other");
    }

    #[test]
    fn the_channel_header_survives_the_cache() {
        let db = Database::open_in_memory().unwrap();
        let channel: Channel = serde_json::from_value(serde_json::json!({
            "id": "c1", "team_id": "t1", "name": "redac", "display_name": "Discussion",
            "type": "O", "header": "Planning : [ici](https://example.com)"
        }))
        .unwrap();
        db.upsert_channel(&channel).unwrap();
        let cached = db.cached_channels_for_team("t1").unwrap();
        assert_eq!(cached[0].header, "Planning : [ici](https://example.com)");

        let no_header: Channel = serde_json::from_value(serde_json::json!({
            "id": "c2", "team_id": "t1", "name": "x", "display_name": "X", "type": "O", "header": null
        }))
        .unwrap();
        assert_eq!(no_header.header, "");
    }

    #[test]
    fn bookmarks_go_with_the_account() {
        let db = Database::open_in_memory().unwrap();
        db.claim_for_account("a|u1").unwrap();
        db.replace_channel_bookmarks("c1", &[bookmark("b1", "Docs")]).unwrap();
        db.claim_for_account("a|u2").unwrap();
        assert!(db.cached_channel_bookmarks("c1").unwrap().is_empty());
    }
}

#[cfg(test)]
mod channel_file_tests {
    use super::*;
    use crate::models::{FileInfo, PostMetadata};

    #[test]
    fn cached_channel_files_come_from_the_channels_messages_newest_first() {
        let db = Database::open_in_memory().unwrap();
        let post = |id: &str, channel_id: &str, create_at: i64, files: Vec<FileInfo>| Post {
            id: id.into(),
            channel_id: channel_id.into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "".into(),
            create_at,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: PostMetadata { files, ..Default::default() },
        };
        let file = |id: &str, name: &str| FileInfo { id: id.into(), name: name.into(), size: 5, ..Default::default() };

        db.upsert_post(&post("p1", "c1", 1000, vec![file("f1", "Plan.PDF")])).unwrap();
        db.upsert_post(&post("p2", "c1", 2000, vec![file("f2", "photo.jpg"), file("f3", "noextension")])).unwrap();
        db.upsert_post(&post("p3", "c2", 3000, vec![file("f4", "elsewhere.txt")])).unwrap();

        let files = db.cached_channel_files("c1").unwrap();
        let ids: Vec<&str> = files.iter().map(|f| f.id.as_str()).collect();
        assert_eq!(ids.len(), 3, "another channel's file left out: {ids:?}");
        assert_eq!(files.last().unwrap().id, "f1", "oldest last");
        assert_eq!(files.last().unwrap().extension, "pdf");
        assert_eq!(files.last().unwrap().post_id, "p1");
        assert!(files.iter().any(|f| f.id == "f3" && f.extension.is_empty()));
    }
}
