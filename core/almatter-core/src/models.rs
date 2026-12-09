use serde::{Deserialize, Deserializer, Serialize};
use std::collections::HashMap;

// Field names and shapes below mirror the real Mattermost REST API responses
// (https://api.mattermost.com) closely enough to deserialize directly with
// serde — only the subset of fields Almatter currently uses is declared;
// serde ignores any other field the server sends.

/// `#[serde(default)]` alone covers a field the server leaves *out*; it does
/// nothing for one the server sends as an explicit `null`, which fails the
/// whole deserialization with "invalid type: null". Mattermost does exactly
/// that all over a post's link-preview metadata (`"images":null` on any page
/// whose Open Graph data has no image), and one such post used to poison
/// everything around it: the channel's entire `/posts` response stopped
/// parsing, so it could never be refreshed from the server again, and the
/// same post arriving live over the WebSocket was dropped on the floor —
/// which is what "messages stopped arriving in this conversation" looked
/// like from the outside.
///
/// Paired with `#[serde(default)]` on every optional field that could
/// plausibly come back null, so a null reads as "nothing here" — the same
/// thing an absent field already meant.
fn null_as_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    D: Deserializer<'de>,
    T: Deserialize<'de> + Default,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Team {
    pub id: String,
    pub name: String,
    pub display_name: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ChannelType {
    #[serde(rename = "O")]
    Public,
    #[serde(rename = "P")]
    Private,
    #[serde(rename = "D")]
    Direct,
    #[serde(rename = "G")]
    Group,
}

impl ChannelType {
    /// Same single-letter codes Mattermost itself uses — reused as-is for
    /// the SQLite cache column so there's no separate encoding to keep in sync.
    pub fn as_code(self) -> &'static str {
        match self {
            ChannelType::Public => "O",
            ChannelType::Private => "P",
            ChannelType::Direct => "D",
            ChannelType::Group => "G",
        }
    }

    pub fn from_code(code: &str) -> Option<Self> {
        match code {
            "O" => Some(ChannelType::Public),
            "P" => Some(ChannelType::Private),
            "D" => Some(ChannelType::Direct),
            "G" => Some(ChannelType::Group),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Channel {
    pub id: String,
    pub team_id: String,
    pub name: String,
    pub display_name: String,
    #[serde(rename = "type")]
    pub channel_type: ChannelType,
    /// Mattermost creates a DM channel record the moment a conversation is
    /// opened, before any message is actually sent — this is what tells a
    /// never-used DM apart from one with real history.
    #[serde(default)]
    pub total_msg_count: i64,
    /// When the last post landed — what the DM list is sorted by (most
    /// recent activity first), same as every real chat client.
    #[serde(default)]
    pub last_post_at: i64,
    /// How many of `total_msg_count` this user has actually seen — not part
    /// of the channel object itself (it comes from the separate channel
    /// membership endpoint), merged in by dispatch.rs after both are
    /// fetched. Defaults to 0 so `total_msg_count - msg_count` overstates
    /// unread rather than silently hiding it if that merge is ever skipped.
    #[serde(default)]
    pub msg_count: i64,
    /// Unread messages that are actual mentions of this user (including
    /// @channel/@all/@here, which the server already counts as mentions) —
    /// same merge-after-the-fact story as msg_count. The UI distinguishes
    /// "something happened" (bold, from msg_count) from "you were mentioned"
    /// (a number badge, from this), matching the official client.
    #[serde(default)]
    pub mention_count: i64,
    /// Whether this user has muted the channel — same merge-after-the-fact
    /// story as msg_count/mention_count, real state comes from `ChannelMember`.
    #[serde(default)]
    pub is_muted: bool,
    /// The channel header: the line of Markdown shown next to the channel's
    /// name, often holding its useful links. Empty for none.
    #[serde(default, deserialize_with = "null_as_default")]
    pub header: String,
}

/// One row of `GET /teams/{id}/channels` — a public channel on the team,
/// whether or not this user has joined it. Deliberately its own type rather
/// than a reuse of `Channel`: this is browse-and-join material, never
/// cached and never carrying per-user read state, and keeping it separate
/// means the browse endpoint's extra fields (purpose, delete_at) don't have
/// to be threaded through the channel cache schema.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PublicChannel {
    pub id: String,
    pub name: String,
    pub display_name: String,
    /// The channel's short description, shown under its name in the browse list. Often empty.
    #[serde(default)]
    pub purpose: String,
    #[serde(default)]
    pub total_msg_count: i64,
    /// Non-zero on an archived channel. The listing endpoint excludes those by default, but a server can still send one.
    #[serde(default)]
    pub delete_at: i64,
}

/// One row of `GET /users/me/teams/{id}/channels/members` — per-user read
/// state for a channel, kept separate from `Channel` (which mirrors
/// `GET .../channels` and knows nothing about who's reading it) and merged
/// onto it by dispatch.rs.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ChannelMember {
    pub channel_id: String,
    #[serde(default)]
    pub msg_count: i64,
    #[serde(default)]
    pub mention_count: i64,
    /// When this user last had the channel open (ms since the epoch) — what
    /// the "new messages" marker is placed after. 0 when absent.
    #[serde(default)]
    pub last_viewed_at: i64,
    /// Absent on servers/responses that don't send it — treated as "not
    /// muted" rather than failing the whole member row.
    #[serde(default, deserialize_with = "null_as_default")]
    pub notify_props: NotifyProps,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct NotifyProps {
    /// Mattermost's own values: "all" (default/unmuted) or "mention" (muted
    /// — only actual mentions still mark the channel unread).
    #[serde(default = "default_mark_unread")]
    pub mark_unread: String,
}

impl Default for NotifyProps {
    fn default() -> Self {
        Self { mark_unread: default_mark_unread() }
    }
}

fn default_mark_unread() -> String {
    "all".to_string()
}

impl ChannelMember {
    pub fn is_muted(&self) -> bool {
        self.notify_props.mark_unread == "mention"
    }
}

/// One row of `GET /channels/{id}/members` — every member of a channel, not
/// just this user's own read state (that's `ChannelMember` above, a
/// different endpoint). Used to resolve a group DM's participant list,
/// since unlike a 1:1 DM, a GM channel's `name` isn't parseable into user
/// ids. Only `user_id` is declared; the response carries the same shape as
/// `ChannelMember` (msg_count, notify_props, ...) but this doesn't need any
/// of that here.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ChannelParticipant {
    pub user_id: String,
}

/// A message the WebSocket saw for the current user (any channel they're
/// in — not just an @mention or DM) — queued in `mention_events` for the UI's
/// poll loop to drain and turn into a desktop notification. `is_mention`
/// distinguishes a message aimed at this user (worth calling out
/// specifically) from a plain message in some other channel: an @mention or
/// DM, but also a reply in a thread they started or a message linking to one
/// of theirs — see `ws::addresses_user`. The name predates those two.
#[derive(Debug, Clone, Serialize)]
pub struct MentionEvent {
    pub post_id: String,
    pub channel_id: String,
    pub author_id: String,
    pub message: String,
    pub created_at: i64,
    pub is_mention: bool,
}

/// Someone reacted to one of *this* user's messages — queued in
/// `reaction_events` for the same poll loop. `message` is the reacted-to
/// text (this user's own), carried along so the notification can quote what
/// was reacted to without a second lookup.
#[derive(Debug, Clone, Serialize)]
pub struct ReactionNotice {
    pub post_id: String,
    pub channel_id: String,
    pub user_id: String,
    pub emoji_name: String,
    pub message: String,
    pub created_at: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AuthenticatedUser {
    pub id: String,
    pub username: String,
    #[serde(default)]
    pub email: String,
    #[serde(default)]
    pub nickname: String,
    #[serde(default)]
    pub first_name: String,
    #[serde(default)]
    pub last_name: String,
}

/// The names this user can change about themselves, with the ones their
/// organisation manages marked: a server whose accounts come from a
/// directory (LDAP, SAML) or a sign-in provider (GitLab, Google, Office 365,
/// OpenID) fills those fields itself and refuses a change to them.
#[derive(Debug, Clone, Serialize)]
pub struct MyProfile {
    pub user: AuthenticatedUser,
    pub first_name_locked: bool,
    pub last_name_locked: bool,
    pub nickname_locked: bool,
}

impl AuthenticatedUser {
    /// Mirrors Mattermost's own fallback order for showing a name: nickname,
    /// then full name, then username.
    pub fn display_name(&self) -> String {
        if !self.nickname.is_empty() {
            return self.nickname.clone();
        }
        let full_name = format!("{} {}", self.first_name, self.last_name);
        let full_name = full_name.trim();
        if !full_name.is_empty() {
            return full_name.to_string();
        }
        self.username.clone()
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Post {
    pub id: String,
    pub channel_id: String,
    /// Empty string (not null/absent) for a top-level post — that's how
    /// Mattermost's API represents "no thread root", so this stays a plain
    /// `String` rather than `Option<String>`.
    #[serde(default, deserialize_with = "null_as_default")]
    pub root_id: String,
    pub user_id: String,
    pub message: String,
    pub create_at: i64,
    /// How many replies this post's thread has — 0 for a post that isn't a
    /// thread root (or has no replies yet). Mattermost includes this
    /// directly on the post object.
    #[serde(default, deserialize_with = "null_as_default")]
    pub reply_count: i64,
    /// When this post was last edited — 0 if it never has been. Mattermost's
    /// own field name and meaning, used to show a subtle "(modifié)" tag.
    #[serde(default, deserialize_with = "null_as_default")]
    pub edit_at: i64,
    /// Pinned to its channel. Mattermost's own field name and meaning — the
    /// server owns this, so it arrives on the post like reply_count does
    /// rather than being tracked separately.
    #[serde(default, deserialize_with = "null_as_default")]
    pub is_pinned: bool,
    #[serde(default, deserialize_with = "null_as_default")]
    pub metadata: PostMetadata,
}

impl Post {
    pub fn is_thread_reply(&self) -> bool {
        !self.root_id.is_empty()
    }
}

/// Reactions and attached files ride along on the post object itself under
/// `metadata` — no separate per-post request needed to get them.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(from = "RawPostMetadata")]
pub struct PostMetadata {
    #[serde(default, deserialize_with = "null_as_default")]
    pub reactions: Vec<Reaction>,
    #[serde(default, deserialize_with = "null_as_default")]
    pub files: Vec<FileInfo>,
    /// A link preview (or bare image embed) the server already generated
    /// for a URL in this post's text — same free ride as reactions/files,
    /// no separate fetch needed. Only populated when the server has
    /// link-preview generation turned on.
    #[serde(default, deserialize_with = "null_as_default")]
    pub embeds: Vec<PostEmbed>,
}

/// `metadata` exactly as the server sends it. Its `images` map — the size,
/// format and frame count of every picture the post links to, keyed by
/// address — is folded into `embeds` on the way in (see the `From` below),
/// so that it is cached with them in the one `embeds_json` column and reaches
/// the app without a second shape to carry.
#[derive(Deserialize)]
struct RawPostMetadata {
    #[serde(default, deserialize_with = "null_as_default")]
    reactions: Vec<Reaction>,
    #[serde(default, deserialize_with = "null_as_default")]
    files: Vec<FileInfo>,
    #[serde(default, deserialize_with = "null_as_default")]
    embeds: Vec<PostEmbed>,
    #[serde(default, deserialize_with = "null_as_default")]
    images: HashMap<String, PostImage>,
}

/// How many linked pictures one post keeps. The map is the server's, but
/// a message can link to any number of pictures, and every one kept is
/// fetched by every reader's app once shown.
const MAX_LINKED_IMAGES: usize = 8;

impl From<RawPostMetadata> for PostMetadata {
    /// A bare picture link already has an `"image"` embed; it gains its size.
    /// A Markdown picture (`![GIF](https://…)`, what the official client's
    /// GIF picker posts) has no embed at all, only its entry in `images`, and
    /// becomes a `"markdown_image"` embed. Entries for a link preview's own
    /// picture are left out: that picture belongs to its card.
    fn from(raw: RawPostMetadata) -> Self {
        let RawPostMetadata { reactions, files, mut embeds, mut images } = raw;
        for embed in &mut embeds {
            // Only ever filled in, never cleared: metadata read back from
            // its own folded form has no `images` map left to take it from.
            if embed.embed_type == "image" {
                if let Some(image) = images.remove(&embed.url) {
                    embed.image = Some(image);
                }
            }
        }
        let preview_pictures: Vec<String> = embeds
            .iter()
            .filter_map(|embed| embed.data.as_ref())
            .flat_map(|data| data.images.iter())
            .flat_map(|image| [image.url.clone(), image.secure_url.clone()])
            .collect();
        let mut markdown: Vec<(String, PostImage)> = images
            .into_iter()
            .filter(|(url, _)| !url.is_empty() && !preview_pictures.contains(url))
            .collect();
        // A map has no order; this keeps the cached JSON stable from one fetch to the next.
        markdown.sort_by(|a, b| a.0.cmp(&b.0));
        embeds.extend(markdown.into_iter().take(MAX_LINKED_IMAGES).map(|(url, image)| PostEmbed {
            embed_type: "markdown_image".into(),
            url,
            data: None,
            image: Some(image),
        }));
        PostMetadata { reactions, files, embeds }
    }
}

/// One entry of the server's `metadata.images`.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct PostImage {
    #[serde(default, deserialize_with = "null_as_default")]
    pub width: i64,
    #[serde(default, deserialize_with = "null_as_default")]
    pub height: i64,
    /// "gif", "png", "jpeg"… as the server read it from the file itself, not from the address.
    #[serde(default, deserialize_with = "null_as_default")]
    pub format: String,
    /// More than one only for an animated picture.
    #[serde(default, deserialize_with = "null_as_default")]
    pub frame_count: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Reaction {
    pub user_id: String,
    pub emoji_name: String,
}

/// One of a channel's bookmarks: the links and files Mattermost (9.4 and
/// later) shows in a bar under the channel header. Almatter only reads them.
///
/// Every field but the ids tolerates being null or missing: bookmarks are
/// recent, servers have shipped them behind a feature flag for a while, and
/// one odd entry must not cost the channel its whole bar (see
/// `MattermostClient::get_channel_bookmarks`, which also reads them one by one).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ChannelBookmark {
    pub id: String,
    pub channel_id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub display_name: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub sort_order: i64,
    /// "link" or "file".
    #[serde(rename = "type", default, deserialize_with = "null_as_default")]
    pub kind: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub link_url: String,
    /// An emoji shortcode ("rocket", without colons) chosen as the icon, or empty.
    #[serde(default, deserialize_with = "null_as_default")]
    pub emoji: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub delete_at: i64,
    /// The attached file, for a "file" bookmark.
    #[serde(default)]
    pub file: Option<FileInfo>,
}

/// One file posted in a channel, as the channel files panel lists it: the
/// file itself plus who posted it, when, and in which message. Mattermost's
/// FileInfo carries all of it (its `user_id` is the uploader); everything but
/// the ids tolerates null or absence, like the other models here.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ChannelFile {
    pub id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub post_id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub user_id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub channel_id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub create_at: i64,
    #[serde(default, deserialize_with = "null_as_default")]
    pub delete_at: i64,
    #[serde(default, deserialize_with = "null_as_default")]
    pub name: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub extension: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub size: i64,
    #[serde(default, deserialize_with = "null_as_default")]
    pub has_preview_image: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct FileInfo {
    pub id: String,
    pub name: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub size: i64,
    /// Pixel dimensions, for a picture — zero for anything else. Kept so the
    /// UI can reserve a thumbnail's box before the thumbnail itself arrives:
    /// a row that changes height after it's drawn makes the conversation jump.
    #[serde(default, deserialize_with = "null_as_default")]
    pub width: i64,
    #[serde(default, deserialize_with = "null_as_default")]
    pub height: i64,
    /// Whether the server made a preview picture for this file (it does for
    /// every image format it can decode — not SVG) — see
    /// `MattermostClient::get_file_preview`.
    #[serde(default, deserialize_with = "null_as_default")]
    pub has_preview_image: bool,
}

/// One entry of a post's `metadata.embeds` — Mattermost generates one of
/// these per URL it recognizes in the message text. `embed_type` is e.g.
/// "opengraph" (a link with real title/description/image data), "image"
/// (a bare image URL — `data` is null), or "link" (recognized but nothing
/// useful to show). Almatter only ever renders the "opengraph" case.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PostEmbed {
    #[serde(rename = "type")]
    pub embed_type: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub url: String,
    /// `null` for every embed type except "opengraph" — `Option` rather
    /// than a bare `OpenGraphData` specifically so those other (far more
    /// common) embed types don't fail this post's whole deserialization.
    #[serde(default)]
    pub data: Option<OpenGraphData>,
    /// The picture's size and frame count, for an "image" or "markdown_image"
    /// embed — see `PostMetadata`'s `From`. Absent from embeds cached before
    /// it was kept, and from every other type.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub image: Option<PostImage>,
}

/// The subset of the real (much larger) Open Graph object this app
/// actually displays — every field defaulted since a real-world page
/// rarely sets all of them.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct OpenGraphData {
    #[serde(default, deserialize_with = "null_as_default")]
    pub title: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub description: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub site_name: String,
    /// Sent as `null`, not omitted, by every page the server found no image
    /// on — see `null_as_default`. This one field is the whole reason that
    /// helper exists.
    #[serde(default, deserialize_with = "null_as_default")]
    pub images: Vec<OpenGraphImage>,
    /// Only on a "permalink" embed, which Mattermost sends in this same
    /// `data` slot when a message links to another one: the linked message,
    /// already filtered by the server to what this user may read. Sharing
    /// the struct keeps one `data` type for every embed; each kind simply
    /// leaves the other's fields at their defaults.
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "Option::is_none")]
    pub post: Option<PreviewPost>,
    /// The linked message's channel — permalink embeds only, like `post`.
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "String::is_empty")]
    pub channel_id: String,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "String::is_empty")]
    pub channel_display_name: String,
}

/// The linked message inside a permalink embed. The server sends a whole
/// post; only what the preview card shows is kept, so the cache stays small.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct PreviewPost {
    #[serde(default, deserialize_with = "null_as_default")]
    pub id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub user_id: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub message: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub create_at: i64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct OpenGraphImage {
    #[serde(default, deserialize_with = "null_as_default")]
    pub url: String,
    #[serde(default, deserialize_with = "null_as_default")]
    pub secure_url: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UserStatus {
    pub user_id: String,
    /// One of Mattermost's own status strings: "online", "away", "dnd", "offline".
    pub status: String,
    /// Picked by hand rather than set by the server or a client's activity
    /// reports. Activity reports never override such a status, so the app
    /// stops sending them on its account. Absent from live `status_change`
    /// events, hence the default.
    #[serde(default)]
    pub manual: bool,
}

/// One row of `GET /users/{id}/preferences/favorite_channel` — Mattermost's
/// generic preference shape, narrowed to the two fields this app reads.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Preference {
    pub name: String,
    pub value: String,
}

/// A server-defined custom emoji (`GET /emoji`). Its image isn't included
/// here — that's a separate per-emoji fetch (`GET /emoji/{id}/image`),
/// cached to disk rather than round-tripped through the FFI's JSON channel.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CustomEmoji {
    pub id: String,
    pub name: String,
}

/// The raw shape of `GET /channels/{id}/posts`: an ordering plus a map, not
/// a plain array.
#[derive(Debug, Deserialize)]
pub struct PostList {
    #[serde(default, deserialize_with = "null_as_default")]
    pub order: Vec<String>,
    /// Deliberately held as raw JSON rather than `HashMap<String, Post>`:
    /// deserializing the map in one go means a single message the models
    /// here can't read takes the entire channel down with it — no refresh,
    /// no history, no new messages, and nothing on screen to say why (see
    /// `null_as_default`). Parsed post by post in `into_ordered_posts`
    /// instead, so an unreadable one costs that one message.
    #[serde(default, deserialize_with = "null_as_default")]
    pub posts: HashMap<String, serde_json::Value>,
}

impl PostList {
    /// Flattens into the order the server reported, newest-first as
    /// Mattermost sends it. Each post's `reply_count` is recomputed by
    /// counting replies actually present in this batch and merged in with
    /// whatever the server sent — the server's own field turned out not to
    /// be reliably populated on every deployment, so this is the figure
    /// actually trusted for display.
    pub fn into_ordered_posts(self) -> Vec<Post> {
        let mut posts: HashMap<String, Post> = HashMap::with_capacity(self.posts.len());
        for (id, raw) in self.posts {
            match serde_json::from_value::<Post>(raw) {
                Ok(post) => {
                    posts.insert(id, post);
                }
                Err(e) => crate::db::log("api", &format!("skipped an unreadable post {id}: {e}")),
            }
        }
        let mut reply_counts: HashMap<String, i64> = HashMap::new();
        for post in posts.values() {
            if !post.root_id.is_empty() {
                *reply_counts.entry(post.root_id.clone()).or_insert(0) += 1;
            }
        }

        self.order
            .into_iter()
            .filter_map(|id| posts.remove(&id))
            .map(|mut post| {
                if let Some(&counted) = reply_counts.get(&post.id) {
                    post.reply_count = post.reply_count.max(counted);
                }
                post
            })
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The exact shape that froze two real conversations: Mattermost sends
    /// `"images":null` (not an empty list, not an absent field) for a link
    /// whose page has no Open Graph image.
    #[test]
    fn a_link_preview_without_images_still_parses() {
        let post = serde_json::json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1",
            "message": "https://example.com", "create_at": 1000,
            "metadata": {
                "embeds": [{
                    "type": "opengraph",
                    "url": "https://example.com",
                    "data": {
                        "title": "Un titre", "description": "", "site_name": "Eldritch Café",
                        "locales_alternate": null, "images": null, "audios": null, "videos": null
                    }
                }]
            }
        });

        let parsed: Post = serde_json::from_value(post).expect("a null image list must not fail the post");
        assert_eq!(parsed.metadata.embeds.len(), 1);
        assert!(parsed.metadata.embeds[0].data.as_ref().unwrap().images.is_empty());
        assert_eq!(parsed.metadata.embeds[0].data.as_ref().unwrap().site_name, "Eldritch Café");
    }

    /// The shapes found on a real server: a GIF posted through the official
    /// client's picker (Markdown, no embed), a bare GIF link ("image" embed),
    /// and a link preview whose own picture is also in `images` and must not
    /// turn into a second picture.
    #[test]
    fn linked_pictures_keep_their_size_and_frame_count() {
        let post = serde_json::json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1",
            "message": "![Enorme GIF](https://media3.giphy.com/a/200.gif?cid=1) https://media.giphy.com/b/giphy.gif https://example.com",
            "create_at": 1000,
            "metadata": {
                "embeds": [
                    { "type": "image", "url": "https://media.giphy.com/b/giphy.gif", "data": null },
                    { "type": "opengraph", "url": "https://example.com",
                      "data": { "title": "T", "images": [{ "url": "https://example.com/og.png", "secure_url": "" }] } }
                ],
                "images": {
                    "https://media3.giphy.com/a/200.gif?cid=1": { "width": 356, "height": 200, "format": "gif", "frame_count": 31 },
                    "https://media.giphy.com/b/giphy.gif": { "width": 480, "height": 270, "format": "gif", "frame_count": 12 },
                    "https://example.com/og.png": { "width": 1200, "height": 630, "format": "png", "frame_count": 0 }
                }
            }
        });

        let parsed: Post = serde_json::from_value(post).unwrap();
        let embeds = &parsed.metadata.embeds;
        assert_eq!(embeds.len(), 3, "the preview's own picture must not become a third picture");

        let bare = embeds.iter().find(|e| e.embed_type == "image").unwrap();
        assert_eq!(bare.image.as_ref().map(|i| (i.width, i.frame_count)), Some((480, 12)));

        let markdown = embeds.iter().find(|e| e.embed_type == "markdown_image").unwrap();
        assert_eq!(markdown.url, "https://media3.giphy.com/a/200.gif?cid=1");
        assert_eq!(markdown.image.as_ref().map(|i| (i.height, i.format.as_str())), Some((200, "gif")));

        // What is cached is the folded form; reading it back must give the same thing.
        let json = serde_json::to_string(&parsed.metadata).unwrap();
        let again: PostMetadata = serde_json::from_str(&json).unwrap();
        assert_eq!(again.embeds.len(), 3);
        assert_eq!(again.embeds.iter().filter(|e| e.image.is_some()).count(), 2);
    }

    /// `"images": null`, and a map larger than anyone should post, stay harmless.
    #[test]
    fn linked_pictures_are_capped() {
        let images: serde_json::Map<String, serde_json::Value> = (0..50)
            .map(|i| (format!("https://x.example/{i:02}.gif"), serde_json::json!({ "width": 10, "height": 10, "format": "gif", "frame_count": 2 })))
            .collect();
        let metadata: PostMetadata = serde_json::from_value(serde_json::json!({ "images": images })).unwrap();
        assert_eq!(metadata.embeds.len(), MAX_LINKED_IMAGES);
        let none: PostMetadata = serde_json::from_value(serde_json::json!({ "images": null })).unwrap();
        assert!(none.embeds.is_empty());
    }

    /// Mattermost's `PreviewPost`, as it rides in a message that links to
    /// another one: no url, and the linked post nested whole in `data`.
    #[test]
    fn a_link_to_another_message_keeps_its_preview() {
        let post = serde_json::json!({
            "id": "p2", "channel_id": "c2", "user_id": "u2",
            "message": "vu ici https://chat.example/equipe/pl/p1", "create_at": 2000,
            "metadata": {
                "embeds": [{
                    "type": "permalink",
                    "data": {
                        "post_id": "p1",
                        "post": {
                            "id": "p1", "channel_id": "c1", "user_id": "u1",
                            "message": "le message d'origine", "create_at": 1000,
                            "metadata": { "embeds": null, "files": null }
                        },
                        "team_name": "equipe", "channel_display_name": "Général",
                        "channel_type": "O", "channel_id": "c1"
                    }
                }]
            }
        });

        let parsed: Post = serde_json::from_value(post).expect("a permalink embed must parse");
        let data = parsed.metadata.embeds[0].data.as_ref().unwrap();
        let linked = data.post.as_ref().unwrap();
        assert_eq!(linked.id, "p1");
        assert_eq!(linked.user_id, "u1");
        assert_eq!(linked.message, "le message d'origine");
        assert_eq!(data.channel_id, "c1");
        assert_eq!(data.channel_display_name, "Général");

        // And it survives the trip through the cache's JSON column.
        let round_trip: PostEmbed = serde_json::from_str(&serde_json::to_string(&parsed.metadata.embeds[0]).unwrap()).unwrap();
        assert_eq!(round_trip.data.unwrap().post.unwrap().message, "le message d'origine");
    }

    /// Nulls anywhere else in a post's metadata are the same story, and cost
    /// the same thing if they fail — so none of them may.
    #[test]
    fn nulls_across_a_posts_metadata_read_as_empty() {
        let post = serde_json::json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hi", "create_at": 1000,
            "root_id": null, "reply_count": null, "edit_at": null, "is_pinned": null,
            "metadata": { "reactions": null, "files": null, "embeds": null }
        });

        let parsed: Post = serde_json::from_value(post).expect("nulls must read as empty, not fail");
        assert_eq!(parsed.root_id, "");
        assert_eq!(parsed.reply_count, 0);
        assert!(!parsed.is_pinned);
        assert!(parsed.metadata.reactions.is_empty());
        assert!(parsed.metadata.files.is_empty());
        assert!(parsed.metadata.embeds.is_empty());
    }

    /// Even for a shape nothing here anticipated, one bad message must cost
    /// one message — not the whole channel, which is what made the original
    /// bug look like "this conversation stopped receiving anything".
    #[test]
    fn one_unreadable_post_does_not_take_the_rest_of_the_channel_with_it() {
        let list: PostList = serde_json::from_value(serde_json::json!({
            "order": ["p3", "p2", "p1"],
            "posts": {
                "p1": { "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "first", "create_at": 1000 },
                "p2": { "id": "p2", "channel_id": "c1", "user_id": "u1", "create_at": 2000 },
                "p3": { "id": "p3", "channel_id": "c1", "user_id": "u1", "message": "third", "create_at": 3000 }
            }
        }))
        .expect("the list itself must still parse");

        let posts = list.into_ordered_posts();

        assert_eq!(posts.len(), 2, "only the post missing a message should be dropped");
        assert_eq!(posts.iter().map(|p| p.id.as_str()).collect::<Vec<_>>(), vec!["p3", "p1"]);
    }
}
