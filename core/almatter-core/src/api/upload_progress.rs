//! How far each running file upload has got, for the composer's progress
//! bar. The app names an upload with an id of its own when it starts it
//! (`UploadFile`'s `upload_id`) and asks with that id (`UploadProgress`)
//! while the upload call is still running on another thread: the FFI is one
//! blocking JSON call per request, so the app polls rather than being called
//! back.
//!
//! An entry lives exactly as long as its upload: the [`Tracker`] the upload
//! holds removes it when dropped, success, error or panic alike, so the map
//! never grows past the uploads actually running.

use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

struct Entry {
    sent: Arc<AtomicU64>,
    total: u64,
}

fn entries() -> &'static Mutex<HashMap<String, Entry>> {
    static ENTRIES: OnceLock<Mutex<HashMap<String, Entry>>> = OnceLock::new();
    ENTRIES.get_or_init(|| Mutex::new(HashMap::new()))
}

/// One upload's entry in the map, removed again on drop.
pub struct Tracker {
    id: String,
    sent: Arc<AtomicU64>,
}

impl Tracker {
    /// Registers `id` for an upload of `total` bytes, nothing sent yet. An id
    /// already in use (the app reusing one by mistake) is taken over: the
    /// newer upload is the one being watched.
    pub fn start(id: String, total: u64) -> Tracker {
        let sent = Arc::new(AtomicU64::new(0));
        if let Ok(mut map) = entries().lock() {
            map.insert(id.clone(), Entry { sent: Arc::clone(&sent), total });
        }
        Tracker { id, sent }
    }

    /// The counter the request body adds to as the HTTP client takes each
    /// chunk to send.
    pub fn counter(&self) -> Arc<AtomicU64> {
        Arc::clone(&self.sent)
    }
}

impl Drop for Tracker {
    fn drop(&mut self) {
        if let Ok(mut map) = entries().lock() {
            // Only our own entry: a newer upload may have taken the id over.
            if map.get(&self.id).is_some_and(|e| Arc::ptr_eq(&e.sent, &self.sent)) {
                map.remove(&self.id);
            }
        }
    }
}

/// Bytes sent so far and the total, or `None` for an id with no upload
/// running (not started yet, or already over).
pub fn progress(id: &str) -> Option<(u64, u64)> {
    let map = entries().lock().ok()?;
    let entry = map.get(id)?;
    Some((entry.sent.load(Ordering::Relaxed).min(entry.total), entry.total))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_entry_lives_as_long_as_its_tracker() {
        let tracker = Tracker::start("t1".into(), 100);
        assert_eq!(progress("t1"), Some((0, 100)));
        tracker.counter().fetch_add(40, Ordering::Relaxed);
        assert_eq!(progress("t1"), Some((40, 100)));
        drop(tracker);
        assert_eq!(progress("t1"), None);
    }

    #[test]
    fn sent_never_reads_past_the_total() {
        let tracker = Tracker::start("t2".into(), 10);
        tracker.counter().fetch_add(25, Ordering::Relaxed);
        assert_eq!(progress("t2"), Some((10, 10)));
    }

    #[test]
    fn an_old_tracker_does_not_remove_the_upload_that_took_its_id_over() {
        let old = Tracker::start("t3".into(), 10);
        let new = Tracker::start("t3".into(), 20);
        drop(old);
        assert_eq!(progress("t3"), Some((0, 20)));
        drop(new);
        assert_eq!(progress("t3"), None);
    }
}
