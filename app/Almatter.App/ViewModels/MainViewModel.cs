using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Almatter.App.Diagnostics;
using Almatter.App.Interop;
using Almatter.App.Localization;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    /// <summary>
    /// A person's colour, for their initials and their name: eight hues
    /// spread evenly around the colour wheel (red, orange, olive, green,
    /// teal, blue, violet, pink) so two people seldom look alike, each dark
    /// enough for white initials (4,9:1 or more).
    /// </summary>
    internal static readonly string[] AvatarPalette =
        ["#B0504A", "#A85F1C", "#7F6C1E", "#3B7A4A", "#23797C", "#3E6DB0", "#7E55B8", "#A8467F"];

    private readonly MattermostService _service;
    private readonly Session _session;

    /// <summary>Every channel (public/private/direct) loaded for the active team, so a click can find any of them by id.</summary>
    private List<ChannelDto> _loadedChannels = [];
    /// <summary>
    /// Direct-message channel id -> the other participant's display name (DM channels don't carry a useful display_name of their own).
    /// Concurrent because the polling loop reads it (a notification's title) while the UI thread rebuilds it.
    /// </summary>
    private ConcurrentDictionary<string, string> _dmDisplayNames = new();
    /// <summary>Channel ids favorited via the server's own preferences store — mirrors the official clients rather than being an Almatter-only flag.</summary>
    private HashSet<string> _favoriteChannelIds = [];
    /// <summary>
    /// Channel id -> the name this user gave it for themselves ("Renommer pour moi"). Nobody else sees these; they live in the server's preferences so they follow the account between devices.
    /// Concurrent for the same reason as <see cref="_dmDisplayNames"/>.
    /// </summary>
    private ConcurrentDictionary<string, string> _channelAliases = new();
    private string? _activeChannelId;
    /// <summary>Set once the team is known (cache or network) — search needs it, since Mattermost search is scoped per team.</summary>
    private string? _teamId;
    /// <summary>The team's URL name ("mon-equipe", not its display name) — the middle part of a link to a message.</summary>
    private string? _teamUrlName;
    /// <summary>
    /// What the message list currently shows, as "id:edit_at" per message.
    /// The edit stamp is part of the key on purpose: keyed on id alone, a
    /// message edited by someone else compared equal and stayed stale on
    /// screen until the channel was reopened.
    /// </summary>
    private List<string> _lastRenderedPostKeys = [];

    /// <summary>
    /// The cheap fingerprint of the active channel as of the last poll tick,
    /// with the channel it belongs to. Lets the loop skip re-reading (and
    /// re-marshalling, and re-deserializing) every message just to find out
    /// that nothing moved — the overwhelmingly common case.
    /// </summary>
    private (string ChannelId, (long, long, long, long, long, long) Revision)? _lastChannelRevision;

    /// <summary>Same, for the open thread panel.</summary>
    private (string RootId, (long, long, long, long, long, long) Revision)? _lastThreadRevision;
    private List<string> _lastRenderedOutboxIds = [];
    private bool _pollingStarted;
    private CancellationTokenSource? _pollingCts;
    /// <summary>
    /// True right after jumping to a message that isn't among the channel's
    /// recent ones — the list is showing a window around that old message rather than the channel's
    /// live tail, so the polling loop below must not silently swap it back to
    /// "the most recent messages" a couple of seconds later. Cleared on the
    /// next real channel switch.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReturnToLiveButton))]
    public partial bool IsViewingJumpedMessage { get; set; }

    /// <summary>True while the conversation is scrolled away from its newest message.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReturnToLiveButton))]
    public partial bool IsAwayFromLiveTail { get; set; }

    /// <summary>
    /// The "back to the latest message" button — also the discoverable way
    /// out of the jumped-to-an-older-message state, where live updates are
    /// suspended on purpose. Shown for that state even at the bottom of the
    /// list: the bottom of a jumped-to window isn't the live conversation,
    /// and hiding the button there left the channel silently frozen.
    /// </summary>
    public bool ShowReturnToLiveButton => IsAwayFromLiveTail || IsViewingJumpedMessage;

    [ObservableProperty]
    public partial string TeamName { get; set; } = "";

    [ObservableProperty]
    public partial string CoreVersion { get; set; } = "?";

    [ObservableProperty]
    public partial string ActiveChannelName { get; set; } = "";

    public string ComposerPlaceholder => Loc.S.WriteInChannel(ActiveChannelName);

    partial void OnActiveChannelNameChanged(string value) => OnPropertyChanged(nameof(ComposerPlaceholder));

    /// <summary>
    /// The open channel's real name, shown small under the header when this
    /// user renamed it for themselves — so "#support-n2" in a colleague's
    /// message can still be matched to the channel on screen. Empty for a
    /// channel that kept its own name.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveChannelOriginalName))]
    public partial string ActiveChannelOriginalName { get; set; } = "";

    public bool HasActiveChannelOriginalName => ActiveChannelOriginalName.Length > 0;

    private void ShowActiveChannelName(ChannelDto channel)
    {
        // A rename comes through here too and must not close the panel;
        // only arriving in another channel does.
        if (_membersChannelId != channel.Id)
        {
            ResetMembersPanel();
        }
        ActiveChannelName = ChannelDisplayName(channel);
        var original = ChannelOriginalName(channel);
        ActiveChannelOriginalName = ActiveChannelName == original ? "" : original;
        ShowActiveChannelHeader(channel.Header);
    }

    /// <summary>
    /// The channel header, behind the icon in the channel header bar: the
    /// whole Markdown, line breaks, lists and all, drawn by the same
    /// templates as a message in the bubble the icon opens. Refreshed
    /// whenever the channel list is, and live when the server announces a
    /// change (channel_updated, see RefreshChannelBadgesFromCacheAsync).
    /// </summary>
    private void ShowActiveChannelHeader(string header)
    {
        var blank = string.IsNullOrWhiteSpace(header);
        ActiveChannelHeaderBlocks = blank ? [] : MessageTextParser.ParseBlocks(header);
        HasActiveChannelTopic = !blank;
    }

    [ObservableProperty]
    public partial IReadOnlyList<MessageBlock> ActiveChannelHeaderBlocks { get; set; } = [];

    /// <summary>Whether the channel has a header — what shows its icon.</summary>
    [ObservableProperty]
    public partial bool HasActiveChannelTopic { get; set; }

    /// <summary>"X est en train d'écrire…" above the composer — empty when nobody currently is. Refreshed by the poll loop, cleared immediately on channel switch so it doesn't briefly show the previous channel's typers.</summary>
    [ObservableProperty]
    public partial string TypingIndicatorText { get; set; } = "";

    /// <summary>Only true while there is nothing at all to show yet — a cache hit skips straight past this.</summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; } = true;

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>Bound to the main composer's TextBox.</summary>
    [ObservableProperty]
    public partial string ComposeText { get; set; } = "";

    /// <summary>Bound to the thread panel's reply TextBox — kept separate so switching threads doesn't lose a half-typed main-composer message.</summary>
    [ObservableProperty]
    public partial string ThreadComposeText { get; set; } = "";

    private DateTime _lastComposerTypingSentAt = DateTime.MinValue;
    private DateTime _lastThreadTypingSentAt = DateTime.MinValue;

    /// <summary>Matches how often Mattermost's own clients re-send a typing ping while you keep typing — see GetTypingUsers' TYPING_TTL_MILLIS on the receive side for the corresponding expiry window.</summary>
    private static readonly TimeSpan TypingResendInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the UI checks the cache for anything new. This is what sets
    /// the delay between a message landing on the WebSocket and the app
    /// showing it (or raising its notification) — the official client is
    /// push-based and effectively instant, so any interval here is a visible
    /// handicap.
    ///
    /// It was two seconds when a tick meant re-reading, re-marshalling and
    /// re-deserializing every message in the channel: ~6 ms and 150 KB of
    /// JSON, too much to run often. With the change probe an idle tick is
    /// 0,35 ms of cache reads and a few hundred bytes, so most of that
    /// saving is better spent on responsiveness than banked.
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// The same loop, while the window is minimised or behind another app.
    ///
    /// Everything the fast cadence buys — a message appearing, a typing
    /// indicator, the scroll staying put — is invisible when nobody is
    /// looking at the window, and the loop was still doing five or six
    /// round trips into the Rust core every 400 ms regardless: two and a
    /// half wake-ups a second, all day, on a machine sitting in the tray.
    /// The one thing that does still matter is a mention notification, and
    /// two seconds late is not a notification anyone notices being late.
    /// The WebSocket keeps filling the cache either way, so nothing is
    /// missed — it is only read back less often.
    /// </summary>
    private static readonly TimeSpan BackgroundPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Retrying queued messages is a NETWORK call, unlike everything else in
    /// the loop, so it keeps its own slower cadence — otherwise speeding the
    /// loop up would have it hammering an unreachable server every 400 ms.
    /// </summary>
    private static readonly TimeSpan OutboxFlushInterval = TimeSpan.FromSeconds(5);

    private DateTime _lastOutboxFlushAt = DateTime.MinValue;

    partial void OnComposeTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || _activeChannelId is not { } channelId
            || DateTime.UtcNow - _lastComposerTypingSentAt < TypingResendInterval)
        {
            return;
        }
        _lastComposerTypingSentAt = DateTime.UtcNow;
        _ = PingTypingAsync(channelId, parentId: "");
    }

    partial void OnThreadComposeTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || (_openThreadChannelId ?? _activeChannelId) is not { } channelId || _openThreadRootId is not { } rootId
            || DateTime.UtcNow - _lastThreadTypingSentAt < TypingResendInterval)
        {
            return;
        }
        _lastThreadTypingSentAt = DateTime.UtcNow;
        _ = PingTypingAsync(channelId, rootId);
    }

    private async Task PingTypingAsync(string channelId, string parentId)
    {
        try
        {
            await _service.SendTypingAsync(channelId, parentId);
        }
        catch
        {
            // Best-effort — the only thing that depends on this is someone else's "is typing" indicator, nothing on this end.
        }
    }

    /// <summary>Files already uploaded and waiting to go out with the main composer's next message.</summary>
    public ObservableCollection<PendingAttachmentItem> PendingAttachments { get; } = [];

    /// <summary>Same as <see cref="PendingAttachments"/>, for the thread reply composer.</summary>
    public ObservableCollection<PendingAttachmentItem> ThreadPendingAttachments { get; } = [];

    /// <summary>
    /// Set by MainWindow's code-behind to the platform file picker — the
    /// ViewModel can't reach <c>IStorageProvider</c> itself, since that's
    /// tied to the window (<c>TopLevel</c>), not the DataContext. Returns
    /// the chosen local paths, empty if the user cancelled.
    /// </summary>
    public Func<Task<IReadOnlyList<string>>>? PickFilesAsync { get; set; }

    /// <summary>
    /// Set by MainWindow's code-behind to the platform "save as" dialog, for
    /// the same reason as <see cref="PickFilesAsync"/>. Given the attachment's
    /// name as a suggestion; returns the chosen local path, null if the user
    /// cancelled.
    /// </summary>
    public Func<string, Task<string?>>? PickSavePathAsync { get; set; }

    /// <summary>Search panel — opened via the magnifying-glass icon in the channel header.</summary>
    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = "";

    /// <summary>True once a non-empty search has actually run — distinguishes "nothing typed yet" from "searched, found nothing" for the empty-state message.</summary>
    [ObservableProperty]
    public partial bool HasSearched { get; set; }

    [ObservableProperty]
    public partial bool HasSearchResults { get; set; }

    /// <summary>Drives the "Aucun résultat" empty state — distinct from simply "not searched yet".</summary>
    public bool NoSearchResults => HasSearched && !HasSearchResults;

    partial void OnHasSearchedChanged(bool value) => OnPropertyChanged(nameof(NoSearchResults));
    partial void OnHasSearchResultsChanged(bool value) => OnPropertyChanged(nameof(NoSearchResults));

    public ObservableCollection<SearchResultItem> SearchResults { get; } = [];

    /// <summary>Browse-and-join panel — opened via the + next to the CANAUX section header.</summary>
    [ObservableProperty]
    public partial bool IsBrowseChannelsOpen { get; set; }

    [ObservableProperty]
    public partial string BrowseChannelsQuery { get; set; } = "";

    /// <summary>True while the public-channel list is being fetched.</summary>
    [ObservableProperty]
    public partial bool IsBrowsingChannels { get; set; }

    [ObservableProperty]
    public partial string? BrowseChannelsError { get; set; }

    /// <summary>The filtered view of <see cref="_browsableChannels"/> that the panel actually lists.</summary>
    public ObservableCollection<BrowseChannelItem> BrowseChannelResults { get; } = [];

    /// <summary>Every joinable channel fetched this time the panel was opened, before the text filter.</summary>
    private List<BrowseChannelItem> _browsableChannels = [];

    /// <summary>
    /// The empty state. Deliberately false while loading or on an error, so
    /// "aucun canal" never shows on top of a spinner or an error message —
    /// three different situations that would otherwise read the same.
    /// </summary>
    public bool NoBrowseChannelResults =>
        !IsBrowsingChannels && BrowseChannelsError is null && BrowseChannelResults.Count == 0;

    partial void OnBrowseChannelsQueryChanged(string value) => ApplyBrowseChannelsFilter();
    partial void OnIsBrowsingChannelsChanged(bool value) => OnPropertyChanged(nameof(NoBrowseChannelResults));
    partial void OnBrowseChannelsErrorChanged(string? value) => OnPropertyChanged(nameof(NoBrowseChannelResults));

    /// <summary>"Start a conversation" panel — opened via the + next to the MESSAGES PRIVÉS section header.</summary>
    [ObservableProperty]
    public partial bool IsNewConversationOpen { get; set; }

    [ObservableProperty]
    public partial string NewConversationQuery { get; set; } = "";

    [ObservableProperty]
    public partial bool IsSearchingPeople { get; set; }

    [ObservableProperty]
    public partial string? NewConversationError { get; set; }

    public ObservableCollection<DirectoryUserItem> PeopleResults { get; } = [];

    /// <summary>Same three-way distinction as the channel browser: never show "personne" over a spinner or an error.</summary>
    public bool NoPeopleResults =>
        !IsSearchingPeople && NewConversationError is null && PeopleResults.Count == 0;

    partial void OnNewConversationQueryChanged(string value) => _ = SearchPeopleAsync();
    partial void OnIsSearchingPeopleChanged(bool value) => OnPropertyChanged(nameof(NoPeopleResults));
    partial void OnNewConversationErrorChanged(string? value) => OnPropertyChanged(nameof(NoPeopleResults));

    /// <summary>Whether the thread panel is showing a thread right now — opened by clicking a message's reply count.</summary>
    [ObservableProperty]
    public partial bool IsThreadOpen { get; set; }

    [ObservableProperty]
    public partial MessageItem? ThreadRootMessage { get; set; }

    /// <summary>Collapsible sidebar sections — collapsing "Canaux" gives "Messages privés" more room, and vice versa.</summary>
    [ObservableProperty]
    public partial bool IsChannelsSectionExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsDirectMessagesSectionExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsFavoritesSectionExpanded { get; set; } = true;

    /// <summary>What's typed in the box at the top of the sidebar: hides every favorite, channel and DM whose name doesn't contain it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarFiltered), nameof(ShowFavoritesList), nameof(ShowChannelsList), nameof(ShowDirectMessagesList))]
    public partial string SidebarFilter { get; set; } = "";

    public bool IsSidebarFiltered => !string.IsNullOrWhiteSpace(SidebarFilter);

    // A collapsed section would hide its matches, so filtering opens them
    // all without touching the remembered collapsed/expanded state.
    public bool ShowFavoritesList => IsFavoritesSectionExpanded || IsSidebarFiltered;
    public bool ShowChannelsList => IsChannelsSectionExpanded || IsSidebarFiltered;
    public bool ShowDirectMessagesList => IsDirectMessagesSectionExpanded || IsSidebarFiltered;

    /// <summary>Whether the settings window is open — opened via the gear icon at the bottom of the sidebar.</summary>
    [ObservableProperty]
    public partial bool IsSettingsOpen { get; set; }

    /// <summary>Status picker — opened by clicking your own name/avatar at the bottom of the sidebar.</summary>
    [ObservableProperty]
    public partial bool IsStatusPickerOpen { get; set; }

    /// <summary>
    /// This user's own presence — defaults to Online since that's what a
    /// freshly-authenticated Mattermost session starts as server-side; the
    /// real value is fetched once the session is up (see LoadAsync) and
    /// updated locally the moment the user picks a new one, without waiting
    /// on a round trip.
    /// </summary>
    [ObservableProperty]
    public partial PresenceStatus MyStatus { get; set; } = PresenceStatus.Online;

    public string MyStatusLabel => PresenceText.Label(MyStatus);

    public IBrush MyPresenceBrush => ColorTokens.Presence(MyStatus);

    partial void OnMyStatusChanged(PresenceStatus value)
    {
        OnPropertyChanged(nameof(MyStatusLabel));
        OnPropertyChanged(nameof(MyPresenceBrush));

        // Own messages carry the same dot as everyone else's, so picking a
        // new status has to repaint them too — and the presence table is
        // what every message row reads from, so it is the thing to update.
        _presenceByUserId[_session.User.Id] = value;
        ApplyPresenceToMessages();
    }

    /// <summary>The channel's pinned-messages panel.</summary>
    [ObservableProperty]
    public partial bool IsPinnedPanelOpen { get; set; }

    /// <summary>What the channel header's pin button shows next to it — 0 hides the count entirely rather than showing a zero.</summary>
    [ObservableProperty]
    public partial int PinnedCount { get; set; }

    partial void OnPinnedCountChanged(int value) => OnPropertyChanged(nameof(HasPinnedMessages));

    public bool HasPinnedMessages => PinnedCount > 0;

    public ObservableCollection<PinnedMessageItem> PinnedMessages { get; } = [];

    /// <summary>The bar under the channel header: the channel's bookmarks, in the server's order. Hidden when there are none.</summary>
    public ObservableCollection<BookmarkItem> Bookmarks { get; } = [];

    [ObservableProperty]
    public partial bool HasBookmarks { get; set; }

    /// <summary>The bookmark stamp last painted, per channel — the poll repaints the bar when the core's stamp moves (a colleague added one, say).</summary>
    private (string ChannelId, long Stamp)? _lastBookmarksStamp;

    /// <summary>The channel's member list panel, opened from the header.</summary>
    [ObservableProperty]
    public partial bool IsMembersPanelOpen { get; set; }

    [ObservableProperty]
    public partial string MembersQuery { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoMemberResults))]
    public partial bool IsLoadingMembers { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoMemberResults))]
    public partial string? MembersError { get; set; }

    /// <summary>The members matching the filter box, online people first.</summary>
    /// Replaced whole on every filter change: one notification for the list,
    /// where clearing and re-adding sent one per member, per keystroke.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoMemberResults))]
    public partial IReadOnlyList<ChannelMemberItem> ChannelMemberResults { get; set; } = [];

    /// <summary>Shown next to the panel title — the whole channel's size, not the filtered count.</summary>
    [ObservableProperty]
    public partial int ChannelMemberCount { get; set; }

    /// <summary>Same three-way distinction as the other panels: never "personne" over a spinner or an error.</summary>
    public bool NoMemberResults => !IsLoadingMembers && MembersError is null && ChannelMemberResults.Count == 0;

    private List<ChannelMemberItem> _channelMembers = [];

    /// <summary>The channel the member list above belongs to; a load that comes back for another one is dropped.</summary>
    private string? _membersChannelId;

    partial void OnMembersQueryChanged(string value) => ApplyMembersFilter();

    /// <summary>Emoji picker — opened from a message's "+" button, or from either composer's smiley.</summary>
    [ObservableProperty]
    public partial bool IsEmojiPickerOpen { get; set; }

    /// <summary>Narrows both emoji grids as it's typed. Cleared every time the picker opens — a stale filter would look like an empty picker.</summary>
    [ObservableProperty]
    public partial string EmojiSearchText { get; set; } = "";

    partial void OnEmojiSearchTextChanged(string value) => RefreshEmojiResults();

    private EmojiPickerTarget _emojiPickerTarget = EmojiPickerTarget.Reaction;

    public string EmojiPickerTitle =>
        _emojiPickerTarget == EmojiPickerTarget.Reaction ? Loc.S.ChooseReaction : Loc.S.InsertEmoji;

    public bool IsEmojiSearchActive => EmojiPickerItem.NormalizeQuery(EmojiSearchText).Length > 0;

    /// <summary>
    /// Which composer gets the caret back when the picker closes. The picker
    /// takes focus into its search box on open, so something has to hand it
    /// back deliberately — left to itself, focus lands on whatever comes next
    /// in the tree, and if that happens to be inside the message list, the
    /// list scrolls to it and the conversation appears to jump.
    /// </summary>
    public bool EmojiPickerReturnsToThread { get; private set; }

    /// <summary>The most-used row is a shortcut, not a search result — a search that excludes it would still show it, which reads as a bug.</summary>
    public bool ShowFrequentEmoji => !IsEmojiSearchActive && FrequentEmojiOptions.Count > 0;

    public bool HasStandardEmojiResults => StandardEmojiOptions.Count > 0;
    public bool HasCustomEmojiResults => CustomEmojiOptions.Count > 0;
    public bool HasNoEmojiResults => !HasStandardEmojiResults && !HasCustomEmojiResults;

    private string? _emojiPickerTargetPostId;
    private Task? _customEmojiLoadTask;
    private readonly Dictionary<string, string> _customEmojiIdByName = [];
    /// <summary>
    /// Custom emoji pictures and profile photos, decoded once and shared by
    /// every place that shows them. Both are capped now rather than growing
    /// forever: the server hands every one of them back at 128 × 128, which
    /// is 64 KB of native memory apiece, and a server with a few thousand
    /// custom emoji would have kept every single one for the whole session.
    /// At the size they are actually decoded at now (see
    /// CardImageDecoder.DecodeToFit) these budgets hold roughly a thousand
    /// emoji and several hundred faces — far more than a session shows.
    /// </summary>
    private readonly BoundedBitmapCache _customEmojiImageCache = new(6L * 1024 * 1024);
    private readonly BoundedBitmapCache _avatarImageCache = new(4L * 1024 * 1024);

    /// <summary>The circle an avatar is drawn in at its largest — the 40 px one above a message's first line.</summary>
    private const double AvatarDisplaySize = 40;

    /// <summary>The largest a custom emoji is drawn — the 23 px image in a reaction pill.</summary>
    private const double CustomEmojiDisplaySize = 23;

    /// <summary>
    /// Last known presence per user. The DM list is rebuilt from the cache
    /// whenever a badge changes, which happens on every incoming message —
    /// and a cache-only rebuild cannot ask the server who is online. Without
    /// somewhere to remember it, the first message of the session turned
    /// every contact grey until the app was restarted.
    /// </summary>
    private readonly Dictionary<string, PresenceStatus> _presenceByUserId = [];

    /// <summary>
    /// Message authors already asked about once, so a channel full of
    /// people the DM sidebar has never heard of costs one lookup rather
    /// than one per repaint — and so someone the server returns nothing
    /// for (a deactivated account, say) isn't asked about forever.
    /// </summary>
    private readonly HashSet<string> _presenceAskedForUserIds = [];

    /// <summary>Presence goes stale quickly, so it is re-fetched on this cadence rather than only at startup.</summary>
    private static readonly TimeSpan PresenceRefreshInterval = TimeSpan.FromSeconds(60);

    private DateTime _lastPresenceRefreshAt = DateTime.MinValue;

    /// <summary>
    /// How often the server is told the user is still at the computer. It
    /// marks someone away after five minutes without hearing so (its default
    /// timeout), so once a minute keeps well clear of that.
    /// </summary>
    private static readonly TimeSpan ActivityReportInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// No keyboard or mouse input for this long and the reports stop, letting
    /// the server put the user away by itself a few minutes later — the same
    /// idle threshold the official client uses.
    /// </summary>
    private static readonly TimeSpan IdleThreshold = TimeSpan.FromMinutes(5);

    private DateTime _lastActivityReportAt = DateTime.MinValue;

    /// <summary>Whether the last poll tick found the user idle — coming back from it is reported at once.</summary>
    private bool _wasIdle;

    /// <summary>
    /// After coming back, how long to wait before re-reading this user's
    /// status: the report goes over the socket and the read over HTTP, so
    /// asking straight away can beat the server to it and read "away" again.
    /// Also the gap between further tries while the server still says away.
    /// </summary>
    private static readonly TimeSpan PresenceRecheckDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long, after coming back, the report is repeated until the server
    /// confirms the user is no longer away. One report was not enough: sent
    /// just after the computer wakes, it goes into a connection that died
    /// during sleep and is lost, and the status stayed "away" until the next
    /// minute's report — or longer if that one met the same dead connection.
    /// </summary>
    private static readonly TimeSpan ComeBackConfirmWindow = TimeSpan.FromSeconds(90);

    /// <summary>Until when coming back is still being confirmed; MinValue when not.</summary>
    private DateTime _comeBackConfirmUntil = DateTime.MinValue;

    /// <summary>When the next confirming report and status read are due.</summary>
    private DateTime _nextComeBackCheckAt = DateTime.MinValue;

    /// <summary>
    /// A poll tick later than this after the previous one means the loop was
    /// frozen — the computer slept or hibernated. Counts as coming back even
    /// if the user went to sleep too soon to be counted idle first.
    /// </summary>
    private static readonly TimeSpan SuspendGap = TimeSpan.FromSeconds(30);

    private DateTime _lastPollTickAt = DateTime.MinValue;

    /// <summary>Input this recent means the user is at the computer right now.</summary>
    private static readonly TimeSpan JustUsedInput = TimeSpan.FromSeconds(5);

    /// <summary>
    /// This user's status was picked by hand (here or on another device), as
    /// the server last said. Activity reports never override such a status,
    /// so "away" then is not something to correct.
    /// </summary>
    private bool _myStatusIsManual;

    /// <summary>
    /// A live event changed this user's status: whether it was picked by
    /// hand is not known until the next status read (see ApplyStatuses).
    /// </summary>
    private bool _myStatusManualUnknown;

    /// <summary>Coming back must not override this user's status: picked by hand, or not known yet.</summary>
    private bool MyStatusMayBeManual => _myStatusIsManual || _myStatusManualUnknown;

    /// <summary>The current stretch of "away" has already had its confirm window.</summary>
    private bool _awayPushSpent;

    /// <summary>
    /// How often the return watcher looks at the last input. One system call
    /// and nothing else — none of the poll loop's trips into the core — so
    /// it can afford to look often, and only runs while shown away.
    /// </summary>
    private static readonly TimeSpan ReturnWatchInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>1 while the return watcher runs (Interlocked).</summary>
    private int _returnWatcherRunning;

    /// <summary>Set to 1 by the return watcher when it saw the user come back; the poll loop takes it.</summary>
    private int _returnSeenByWatcher;

    /// <summary>Released to end the poll loop's wait early.</summary>
    private readonly SemaphoreSlim _pollWake = new(0, 1);

    /// <summary>
    /// While shown away, watches for the first touch of the mouse or keyboard
    /// and turns the dot green at that moment. The poll loop only looks every
    /// two seconds with the window in the background, and the server's answer
    /// waited for its next tick too: several seconds in all, where the
    /// official client reacts at once.
    /// </summary>
    private void StartReturnWatcher(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _returnWatcherRunning, 1) == 1)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested
                    && MyStatus is PresenceStatus.Away or PresenceStatus.Offline
                    && !MyStatusMayBeManual)
                {
                    await Task.Delay(ReturnWatchInterval, cancellationToken);
                    if (SystemIdle.IdleTime() is { } idle && idle < ReturnWatchInterval + ReturnWatchInterval)
                    {
                        await Dispatcher.UIThread.InvokeAsync(ShowBackOptimistically);
                        await ReportActivityAsync(isIdle: false);
                        Interlocked.Exchange(ref _returnSeenByWatcher, 1);
                        WakePollLoop();
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Logging out or closing.
            }
            catch (Exception ex)
            {
                CrashLogger.Write("return watcher failed", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _returnWatcherRunning, 0);
            }
        }, cancellationToken);
    }

    private void WakePollLoop()
    {
        try
        {
            _pollWake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already woken.
        }
    }

    /// <summary>
    /// Shows this user available before the server confirms it. Only called
    /// when the server's "away" was not picked by hand, which an activity
    /// report always clears; should it not, the confirm window's status read
    /// a few seconds later puts the server's value back.
    /// </summary>
    private void ShowBackOptimistically()
    {
        if (MyStatus is not (PresenceStatus.Away or PresenceStatus.Offline) || MyStatusMayBeManual)
        {
            return;
        }
        MyStatus = PresenceStatus.Online;
        LogMyStatus("coming back (shown before the server confirms)");
        _presenceByUserId[_session.User.Id] = MyStatus;
        ApplyPresenceToMessages();
    }

    /// <summary>
    /// When the user last picked a status by hand. A presence refresh already
    /// in flight at that moment carries the old value and must not put it back
    /// in the picker.
    /// </summary>
    private DateTime _lastStatusPickedAt = DateTime.MinValue;
    /// <summary>
    /// The size of the box a link preview's image is shown in (MainWindow.axaml
    /// — the card is at most 420 wide, its image strip 160 high). Images are
    /// decoded to cover this and no more.
    /// </summary>
    private const double LinkPreviewImageWidth = 420;
    private const double LinkPreviewImageHeight = 160;

    /// <summary>
    /// Decoded link-preview images, capped at 24 MB of pixels — at the
    /// decode size above that's several dozen cards, comfortably more than a
    /// screen or two of conversation. It used to be an unbounded dictionary of
    /// full-resolution images, measured at 418 MB.
    /// </summary>
    private readonly BoundedBitmapCache _linkPreviewImageCache = new(24L * 1024 * 1024);

    /// <summary>
    /// The largest an attached picture's thumbnail is drawn (MainWindow.axaml
    /// takes its box from AttachmentItem, which gets it from these): one
    /// picture alone in a message, or each of several.
    /// </summary>
    private const double SingleThumbnailMaxWidth = 360;
    private const double SingleThumbnailMaxHeight = 260;
    private const double TileThumbnailMaxWidth = 200;
    private const double TileThumbnailMaxHeight = 150;
    private const double ThumbnailMinSide = 40;

    /// <summary>
    /// Decoded attachment thumbnails, capped like the link-preview images and
    /// for the same reason. Decoded at the size of their box, the largest is
    /// under 1 MB on a 150 % screen, so this holds a few dozen at least.
    /// </summary>
    private readonly BoundedBitmapCache _attachmentThumbnailCache = new(32L * 1024 * 1024);

    /// <summary>Thumbnails that could not be had, and when to ask again — same idea as _linkPreviewImageFailures.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _attachmentThumbnailFailures = new();

    /// <summary>
    /// The window's display scale — 1.5 on a 150 % screen. Set by MainWindow;
    /// images are decoded for physical pixels, so without it they'd look soft
    /// on a high-density display.
    /// </summary>
    public double DisplayScaling { get; set; } = 1.0;

    /// <summary>
    /// Whether the window is genuinely in front of the user — focused and not
    /// minimised. Selecting a channel is not the same as watching it: the app
    /// keeps the last channel selected across a restart and for as long as it
    /// sits minimised or behind another app, and a message arriving there
    /// needs a notification exactly like any other. Written from the UI
    /// thread, read by the polling loop, so the backing field is volatile.
    /// </summary>
    public bool WindowIsInForeground
    {
        get => _windowIsInForeground;
        set
        {
            var wasInForeground = _windowIsInForeground;
            _windowIsInForeground = value;
            if (value && !wasInForeground)
            {
                MarkActiveChannelSeen();
            }
        }
    }

    private volatile bool _windowIsInForeground = true;

    /// <summary>
    /// The window is back in front of the user, so whatever reached the open
    /// channel while it wasn't has now been seen. The polling loop leaves a
    /// channel unread while nobody is looking at it (a message arriving in
    /// the channel the app was left on used to be marked read on the spot,
    /// server included); this is the other half — the moment it is looked at
    /// again. Only asks the server when there is something to clear.
    /// </summary>
    private void MarkActiveChannelSeen()
    {
        if (_activeChannelId is not { } channelId)
        {
            return;
        }
        var channel = _loadedChannels.FirstOrDefault(c => c.Id == channelId);
        if (channel is null || (channel.MsgCount >= channel.TotalMsgCount && channel.MentionCount == 0))
        {
            return;
        }
        MarkChannelViewed(channelId);
    }

    private string? _openThreadRootId;

    public string CurrentUserDisplayName => _session.User.DisplayName;
    public string CurrentUserInitials => _session.User.Initials;

    /// <summary>The server and account of this session — what the sign-in screen is pre-filled with when the session runs out.</summary>
    public string SessionServerUrl => _session.BaseUrl;
    public string SessionLoginId => _session.User.Username;

    /// <summary>The saved server this window shows.</summary>
    public string AccountId => _session.AccountId;

    /// <summary>Own avatar shown at the bottom of the sidebar — same fetch-once-and-cache mechanism as message authors' avatars.</summary>
    [ObservableProperty]
    public partial IBrush? MyAvatarImageBrush { get; set; }

    public AppSettings Settings { get; }

    /// <summary>
    /// Raised whenever the active channel's message list has just been
    /// (re)painted from a channel switch or the initial load — never from
    /// the background poll picking up new messages in an already-open
    /// channel, so scrolling to the newest message doesn't yank the view
    /// out from under someone who's scrolled up reading history.
    /// MainWindow's code-behind scrolls the messages ScrollViewer to the
    /// end in response, since the ViewModel has no view to scroll itself.
    /// </summary>
    public event EventHandler? ScrollMessagesToEndRequested;

    /// <summary>
    /// Raised when live messages were appended to the end of an already-
    /// painted list — not on a channel switch or a jump, which paint from
    /// scratch and scroll themselves. The view decides whether to follow:
    /// only when the reader was already at the bottom, so scrolling up to
    /// read history isn't yanked away by someone else typing.
    /// </summary>
    public event EventHandler? MessagesAppended;

    /// <summary>The thread panel's counterpart to <see cref="MessagesAppended"/>.</summary>
    public event EventHandler? ThreadRepliesAppended;

    /// <summary>What the thread panel currently shows, same "id, edit stamp, reactions" key as the main list.</summary>
    private List<string> _lastRenderedThreadKeys = [];

    /// <summary>The same key for the thread's root, which sits above the replies and so isn't among <see cref="_lastRenderedThreadKeys"/>.</summary>
    private string _lastRenderedThreadRootKey = "";

    /// <summary>
    /// The channel the open thread belongs to. Not necessarily the selected one:
    /// the panel stays open when another channel is picked, and a reply typed
    /// in it has to go where its thread is, not where the sidebar points.
    /// </summary>
    private string? _openThreadChannelId;

    /// <summary>
    /// Raised after jumping to a specific message (from a search result) —
    /// carries the message's id. MainWindow's code-behind scrolls that
    /// specific row into view, since it may be nowhere near the end of
    /// what's currently painted.
    /// </summary>
    public event EventHandler<string>? ScrollToMessageRequested;

    /// <summary>
    /// Raised when the poll loop drains a mention notification for a
    /// channel that isn't currently open. MainWindow's code-behind shows an
    /// actual OS-level notification, since the ViewModel has no way to do
    /// that itself.
    /// </summary>
    public event EventHandler<DesktopNotification>? NotificationReceived;

    /// <summary>Raised right after ComposeText is loaded with a message to edit, so MainWindow's code-behind can focus the composer and put the caret at the end.</summary>
    public event EventHandler? EditComposerRequested;

    /// <summary>Raised right after selecting a channel/DM, so MainWindow's code-behind can focus the main composer — no extra click needed before typing.</summary>
    public event EventHandler? ComposerFocusRequested;

    /// <summary>Raised right after opening a thread (via "X réponses" or the reply-arrow button), so MainWindow's code-behind can focus the thread reply composer.</summary>
    public event EventHandler? ThreadComposerFocusRequested;

    /// <summary>
    /// Raised when a @mention suggestion is accepted (click or Enter/Tab)
    /// — carries the chosen username. Replacing the "@partial" token with
    /// it needs the composer TextBox's actual caret/text, which the
    /// ViewModel doesn't have direct access to, so MainWindow's code-behind
    /// does the text surgery in response to this.
    /// </summary>
    public event EventHandler<string>? MentionSuggestionAccepted;

    public ObservableCollection<ChannelItem> Channels { get; } = [];
    public ObservableCollection<DirectMessageItem> DirectMessages { get; } = [];
    public ObservableCollection<ChannelItem> FavoriteChannels { get; } = [];
    public ObservableCollection<DirectMessageItem> FavoriteDirectMessages { get; } = [];

    /// <summary>Drives the Favoris zone's "drop something here" empty-state hint.</summary>
    public bool HasFavorites => FavoriteChannels.Count > 0 || FavoriteDirectMessages.Count > 0;
    public ObservableCollection<MessageItem> Messages { get; } = [];
    public ObservableCollection<MessageItem> ThreadReplies { get; } = [];

    /// <summary>The count between the thread's root and its replies.</summary>
    public string ThreadReplyCountLabel => Loc.S.ReplyCount(ThreadReplies.Count);

    /// <summary>The composer's @mention autocomplete popup — shared between the main and thread composers (only one can be focused at a time); see MentionPopupIsForThread for which one is currently showing it.</summary>
    public ObservableCollection<MentionSuggestionItem> MentionSuggestions { get; } = [];

    public ObservableCollection<FontChoiceOption> FontChoiceOptions { get; } =
    [
        new()
        {
            Choice = AppFontChoice.Mattermost,
            Preview = AppFonts.Preview(AppFontChoice.Mattermost),
        },
        new()
        {
            Choice = AppFontChoice.System,
            Preview = AppFonts.Preview(AppFontChoice.System),
        },
        new()
        {
            Choice = AppFontChoice.Lato,
            Preview = AppFonts.Preview(AppFontChoice.Lato),
        },
        new()
        {
            Choice = AppFontChoice.Plex,
            Preview = AppFonts.Preview(AppFontChoice.Plex),
        },
    ];

    public ObservableCollection<EmojiStyleOption> EmojiStyleOptions { get; } =
    [
        new() { Style = AppEmojiStyle.System },
        new() { Style = AppEmojiStyle.Twemoji },
    ];

    /// <summary>The Son page's sound menu: the system's own first, then Almatter's, from the quietest-sounding names to the brightest.</summary>
    public ObservableCollection<NotificationSoundOption> NotificationSoundOptions { get; } =
    [
        new() { Sound = AppNotificationSound.Default },
        new() { Sound = AppNotificationSound.Breath },
        new() { Sound = AppNotificationSound.Drop },
        new() { Sound = AppNotificationSound.Wood },
        new() { Sound = AppNotificationSound.Bubble },
        new() { Sound = AppNotificationSound.Chime },
        new() { Sound = AppNotificationSound.Glass },
    ];

    /// <summary>The row the closed menu shows.</summary>
    public NotificationSoundOption CurrentNotificationSoundOption =>
        NotificationSoundOptions.FirstOrDefault(o => o.Sound == Settings.NotificationSound) ?? NotificationSoundOptions[0];

    /// <summary>Whether the sound menu on the Son page is dropped down.</summary>
    [ObservableProperty]
    public partial bool IsSoundMenuOpen { get; set; }

    /// <summary>The message text size as a number, "15,5" or "15.5" depending on the language.</summary>
    public string MessageFontSizeLabel => FormatFontSize(Settings.MessageFontSize);

    public string MessageFontSizeHint => Loc.S.FontSizeRangeHint(
        FormatFontSize(AppSettings.MinMessageFontSize),
        FormatFontSize(AppSettings.DefaultMessageFontSize),
        FormatFontSize(AppSettings.MaxMessageFontSize));

    public bool IsMessageFontSizeNormal => Settings.MessageFontSize == AppSettings.DefaultMessageFontSize;
    public bool CanDecreaseMessageFontSize => Settings.MessageFontSize > AppSettings.MinMessageFontSize;
    public bool CanIncreaseMessageFontSize => Settings.MessageFontSize < AppSettings.MaxMessageFontSize;

    private static string FormatFontSize(double size) => size.ToString("0.#", Loc.Culture);

    public ObservableCollection<LanguageOption> LanguageOptions { get; } =
    [
        new() { Language = AppLanguage.French, Name = "Français" },
        new() { Language = AppLanguage.English, Name = "English" },
    ];

    public ObservableCollection<ThemeOption> ThemeOptions { get; } =
    [
        new()
        {
            Mode = AppThemeMode.System,
            IconData = "M12 3a9 9 0 0 0 0 18zM12 3a9 9 0 0 1 0 18",
        },
        new()
        {
            Mode = AppThemeMode.Light,
            IconData = "M12 7.5a4.5 4.5 0 1 0 0 9 4.5 4.5 0 0 0 0-9zM12 2v2.5M12 19.5V22M2 12h2.5M19.5 12H22M4.9 4.9l1.8 1.8M17.3 17.3l1.8 1.8M19.1 4.9l-1.8 1.8M6.7 17.3l-1.8 1.8",
        },
        new()
        {
            Mode = AppThemeMode.Dark,
            IconData = "M20 14.5A8.5 8.5 0 0 1 9.5 4a8.5 8.5 0 1 0 10.5 10.5z",
        },
    ];

    public ObservableCollection<AccentOption> AccentOptions { get; } =
    [
        new() { Accent = AppAccent.Blue },
        new() { Accent = AppAccent.Teal },
        new() { Accent = AppAccent.Green },
        new() { Accent = AppAccent.Amber },
        new() { Accent = AppAccent.Rose },
        new() { Accent = AppAccent.Violet },
    ];

    /// <summary>
    /// The theme menu's rows: Almatter's own palette first, then the named
    /// themes. Salon, which follows the mode and so has no fixed palette,
    /// sits after the gradient pair.
    /// </summary>
    public ObservableCollection<NamedThemeOption> NamedThemeOptions { get; } =
    [
        new() { Theme = AppNamedTheme.None },
        .. ThemeMenuOrder.Select(id => NamedThemes.Find(id) is { } p
            ? new NamedThemeOption { Theme = id, Palette = p }
            : new NamedThemeOption { Theme = id }),
    ];

    private static readonly AppNamedTheme[] ThemeMenuOrder =
    [
        AppNamedTheme.Cadran,
        AppNamedTheme.Aube,
        AppNamedTheme.Crepuscule,
        AppNamedTheme.Salon,
        AppNamedTheme.Graphite,
        AppNamedTheme.Sapin,
        AppNamedTheme.Nord,
        AppNamedTheme.Escale,
        AppNamedTheme.Cardamome,
        AppNamedTheme.Automne,
        AppNamedTheme.Papier,
    ];

    /// <summary>The Automne theme's accent swatches, shown only while that theme is in force.</summary>
    public ObservableCollection<AutumnAccentOption> AutumnAccentOptions { get; } =
        [.. AutumnAccents.All.Select(accent => new AutumnAccentOption { Accent = accent })];

    /// <summary>Automne is the theme: a fixed palette, but with its own choice of accent.</summary>
    public bool IsAutumnThemeActive => Settings.NamedTheme == AppNamedTheme.Automne;

    /// <summary>Whether the theme menu under the THÈME heading is dropped down.</summary>
    [ObservableProperty]
    public partial bool IsThemeMenuOpen { get; set; }

    /// <summary>
    /// A fixed-palette theme is in force (Nord, Papier…). Checked against
    /// the catalogue rather than just "not None": a saved number this version
    /// doesn't know (a removed theme, say) draws Almatter's own palette, so
    /// it must not hide the appearance settings.
    /// </summary>
    public bool IsNamedThemeActive => NamedThemes.Find(Settings.NamedTheme) is not null;

    /// <summary>Salon is the theme: it follows the mode and the contrast, with its one accent.</summary>
    public bool IsSalonThemeActive => Settings.NamedTheme == AppNamedTheme.Salon;

    /// <summary>
    /// Mode and reduced contrast are shown only when the theme uses them —
    /// Almatter's own palette and Salon. A fixed-palette theme decides both,
    /// so they are hidden rather than greyed out; their saved values are kept.
    /// </summary>
    public bool ShowModeAndContrast => !IsNamedThemeActive;

    /// <summary>Graphite is the theme: like Salon, it follows the mode and the contrast, with its one accent.</summary>
    public bool IsGraphiteThemeActive => Settings.NamedTheme == AppNamedTheme.Graphite;

    /// <summary>Sapin is the theme: like Graphite, it follows the mode and the contrast, with its copper.</summary>
    public bool IsSapinThemeActive => Settings.NamedTheme == AppNamedTheme.Sapin;

    /// <summary>Cadran is the theme: like Graphite, it follows the mode and the contrast, with the same red.</summary>
    public bool IsCadranThemeActive => Settings.NamedTheme == AppNamedTheme.Cadran;

    /// <summary>The light/dark choice, inside the block above. Every theme that shows the contrast setting uses this one too.</summary>
    public bool ShowMode => ShowModeAndContrast;

    /// <summary>The usual accent swatches: only under Almatter's own palette.</summary>
    public bool ShowAccentOptions => !IsNamedThemeActive && !IsSalonThemeActive && !IsGraphiteThemeActive && !IsSapinThemeActive && !IsCadranThemeActive;

    /// <summary>
    /// The composers' rows of files waiting to be sent, dropped while empty:
    /// its spacing would otherwise push the text off the middle of the
    /// one-line composer.
    /// </summary>
    public bool ShowPendingAttachments => PendingAttachments.Count > 0;
    public bool ShowThreadPendingAttachments => ThreadPendingAttachments.Count > 0;

    /// <summary>The row the closed menu shows.</summary>
    public NamedThemeOption CurrentNamedThemeOption =>
        NamedThemeOptions.FirstOrDefault(o => o.IsSelected) ?? NamedThemeOptions[0];

    public string NamedThemeHint =>
        IsAutumnThemeActive ? Loc.S.ThemeHintAutumn
        : IsNamedThemeActive ? Loc.S.ThemeHintActive(CurrentNamedThemeOption.Name)
        : IsSalonThemeActive ? Loc.S.ThemeHintSalon
        : IsGraphiteThemeActive ? Loc.S.ThemeHintGraphite
        : IsSapinThemeActive ? Loc.S.ThemeHintSapin
        : IsCadranThemeActive ? Loc.S.ThemeHintCadran
        : Loc.S.ThemeHintNone;

    /// <summary>
    /// Raised whenever the theme/accent changes — MainWindow's code-behind
    /// applies the full window-resource palette, font and shape tokens in
    /// response, since the ViewModel has no view to touch itself.
    /// </summary>
    public event EventHandler? ThemeResourcesChanged;

    /// <summary>
    /// Raised after the remembered session is cleared — MainWindow's
    /// code-behind reopens a fresh login screen and closes itself in
    /// response, since the ViewModel has no way to manage windows itself.
    /// </summary>
    public event EventHandler? LoggedOut;

    /// <summary>
    /// Raised — after the session has been ended, same as for a logout — when
    /// the server refused the session token. MainWindow's code-behind goes back
    /// to the sign-in screen and says why, rather than leaving a window that
    /// shows its cache and quietly receives nothing.
    /// </summary>
    public event EventHandler? SessionExpired;

    /// <summary>
    /// An emoji was picked for one of the composers. Carries what to type
    /// and which box to type it into; the code-behind does the inserting,
    /// because putting it at the caret (rather than tacked onto the end)
    /// needs the TextBox itself.
    /// </summary>
    public event EventHandler<(string Text, bool IsThread)>? EmojiInsertRequested;

    /// <summary>The emoji picker just opened — its search box should take the caret, so the keyboard is usable straight away.</summary>
    public event EventHandler? EmojiSearchFocusRequested;

    /// <summary>
    /// Raised immediately before a message already in the conversation
    /// changes in a way that can alter its height — reactions, pin state, an
    /// edit. MainWindow notes what the reader is looking at and puts it back
    /// after the change lays out: the list is virtualized, and a row growing
    /// otherwise throws the view dozens of messages away (see
    /// ReadingPositionKeeper). Must be raised synchronously right before the
    /// change, with no await in between.
    /// </summary>
    public event EventHandler? MessageRowsChanging;

    /// <summary>
    /// Every emoji there is, built once. The picker's visible lists are
    /// filtered out of these rather than rebuilt from scratch, so an entry
    /// keeps its identity across keystrokes — which for a custom emoji means
    /// keeping its already-downloaded image instead of re-fetching it.
    /// </summary>
    private readonly List<EmojiPickerItem> _allStandardEmoji = [];

    private readonly List<EmojiPickerItem> _allCustomEmoji = [];

    /// <summary>What the picker shows: the standard set, narrowed by the search box.</summary>
    public ObservableCollection<EmojiPickerItem> StandardEmojiOptions { get; } = [];

    /// <summary>The server's custom emoji — loaded (cache-first, then network) the first time the picker opens.</summary>
    public ObservableCollection<EmojiPickerItem> CustomEmojiOptions { get; } = [];

    /// <summary>The ten emoji picked most often, most-used first — the row at the top of the picker.</summary>
    public ObservableCollection<EmojiPickerItem> FrequentEmojiOptions { get; } = [];

    /// <summary>The most-used few, offered directly on a message's hover bar so a common reaction doesn't need the full picker.</summary>
    public ObservableCollection<EmojiPickerItem> HoverEmojiOptions { get; } = [];

    public ObservableCollection<SkinToneOption> SkinToneOptions { get; } = [];

    /// <summary>
    /// How tall a custom emoji is drawn inside a line of message text. A
    /// little larger than the text itself, as the official client does —
    /// an emoji set to exactly the font size reads as undersized next to
    /// the letters around it.
    /// </summary>
    public double InlineEmojiSize => Settings.MessageFontSize * Almatter.App.Views.MessageInlineText.EmojiScale;

    /// <summary>For plain text that sits beside message text and has to share its lines — a list item's marker.</summary>
    public double MessageLineHeight => Settings.MessageFontSize * Almatter.App.Views.MessageInlineText.LineHeightRatio;

    public MainViewModel(Session session)
    {
        _session = session;
        _service = new MattermostService(session.AccountId);
        MattermostService.SessionExpired += OnSessionExpired;
        AccountHub.Instance.BackgroundUnreadChanged += OnBackgroundUnreadChanged;
        try
        {
            CoreVersion = NativeCore.GetCoreVersion();
        }
        catch
        {
            CoreVersion = "?";
        }

        Settings = SettingsStore.Load();
        ColorTokens.ColoredAuthorNames = Settings.ColoredAuthorNames;

        // Restore the shape the app was left in. The remembered channel is
        // only a preference here: both load paths check it still exists
        // before honouring it, so leaving a channel (or signing in as
        // someone else) falls back to the first one as before.
        IsFavoritesSectionExpanded = Settings.FavoritesExpanded;
        IsChannelsSectionExpanded = Settings.ChannelsExpanded;
        IsDirectMessagesSectionExpanded = Settings.DirectMessagesExpanded;
        _collapsedImagePosts = [.. Settings.CollapsedImagePostIds];
        _collapsedLinkPreviewPosts = [.. Settings.CollapsedLinkPreviewPostIds];
        if (Settings.LastChannelFor(session.AccountId) is { Length: > 0 } lastChannelId)
        {
            _activeChannelId = lastChannelId;
        }

        Loc.Instance.SetLanguage(Settings.Language);
        RefreshLanguageSelection();
        ThreadReplies.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ThreadReplyCountLabel));
        Messages.CollectionChanged += (_, _) => ApplyNewMessagesMarker();
        FavoriteChannels.CollectionChanged += OnSidebarListChanged;
        Channels.CollectionChanged += OnSidebarListChanged;
        FavoriteDirectMessages.CollectionChanged += OnSidebarListChanged;
        DirectMessages.CollectionChanged += OnSidebarListChanged;
        PendingAttachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowPendingAttachments));
        ThreadPendingAttachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowThreadPendingAttachments));
        ApplyTheme();
        RefreshFontChoiceSelection();
        RefreshEmojiStyleSelection();
        RefreshNotificationSoundSelection();
        RefreshFontSizeSelection();
        InitializeEmojiPicker();
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppSettings.ThemeMode) or nameof(AppSettings.ReducedContrast) or nameof(AppSettings.Accent)
                or nameof(AppSettings.NamedTheme) or nameof(AppSettings.AutumnAccent))
            {
                ApplyTheme();
            }
            else if (e.PropertyName == nameof(AppSettings.Language))
            {
                ApplyLanguage();
            }
            else if (e.PropertyName is nameof(AppSettings.FontChoice) or nameof(AppSettings.EmojiStyle))
            {
                RefreshFontChoiceSelection();
                RefreshEmojiStyleSelection();
                // Same channel as a palette swap: MainWindow re-pushes the
                // window resources, AppFontFamily among them.
                ThemeResourcesChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (e.PropertyName == nameof(AppSettings.ShowOriginalNameTips))
            {
                foreach (var channel in Channels.Concat(FavoriteChannels))
                {
                    channel.ShowOriginalNameTip = Settings.ShowOriginalNameTips;
                }
                foreach (var dm in DirectMessages.Concat(FavoriteDirectMessages))
                {
                    dm.ShowOriginalNameTip = Settings.ShowOriginalNameTips;
                }
            }
            else if (e.PropertyName == nameof(AppSettings.PerformanceMode))
            {
                // The shadows are window resources too.
                ThemeResourcesChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (e.PropertyName == nameof(AppSettings.MessageFontSize))
            {
                RefreshFontSizeSelection();
                OnPropertyChanged(nameof(InlineEmojiSize));
                OnPropertyChanged(nameof(MessageLineHeight));
            }
            else if (e.PropertyName == nameof(AppSettings.ColoredAuthorNames))
            {
                ColorTokens.ColoredAuthorNames = Settings.ColoredAuthorNames;
                foreach (var message in Messages.Concat(ThreadReplies))
                {
                    message.RefreshAuthorColor();
                }
                ThreadRootMessage?.RefreshAuthorColor();
            }
            else if (e.PropertyName == nameof(AppSettings.ShowLinkPreviews))
            {
                if (Settings.ShowLinkPreviews)
                {
                    RequestSkippedLinkPreviewImages();
                }
                ApplyLinkedPicturesSetting();
            }
            else if (e.PropertyName == nameof(AppSettings.CheckForUpdates))
            {
                OnCheckForUpdatesSettingChanged();
            }
            else if (e.PropertyName == nameof(AppSettings.NotificationSound))
            {
                RefreshNotificationSoundSelection();
            }
            SettingsStore.Save(Settings);
        };
    }

    /// <summary>
    /// Cache-first: paints instantly from whatever's already in SQLite (if
    /// anything), then refreshes from the network — which also keeps the
    /// cache warm for next time, courtesy of almatter-core's dispatcher.
    /// </summary>
    public async Task LoadAsync()
    {
        ErrorMessage = null;

        var paintedFromCache = await TryLoadFromCacheAsync();
        IsLoading = !paintedFromCache;

        try
        {
            await RefreshFromNetworkAsync();
        }
        catch (MattermostServiceException ex)
        {
            if (!paintedFromCache)
            {
                ErrorMessage = ex.Message;
            }
            // else: keep showing what the cache had; the network refresh can be retried later.
        }
        catch (Exception ex)
        {
            if (!paintedFromCache)
            {
                ErrorMessage = Loc.S.UnexpectedError(ex.Message);
            }
        }
        finally
        {
            IsLoading = false;
        }

        // The saved session may have been refused just now. The window is on its
        // way back to the sign-in screen, and a connection or a polling loop
        // started at this point would outlive it — running under a token the
        // server has already turned down, and (the core keeps one connection
        // per process) leaving nothing free for the next sign-in to start.
        if (Volatile.Read(ref _sessionExpiryHandled) == 1)
        {
            return;
        }

        _ = ResolveMyAvatarAsync();

        // A dropped connection just means the app keeps working off what's
        // in the cache — but the *start* call itself is awaited (not fired
        // and forgotten) and logged, since a swallowed exception here would
        // otherwise look identical to "the socket connected but nothing is
        // arriving" from the outside.
        try
        {
            await _service.StartWebSocketAsync(_session.BaseUrl, _session.Token, _session.User.Id);
            CrashLogger.Write("websocket", "start_web_socket command returned ok");
        }
        catch (Exception ex)
        {
            CrashLogger.Write("websocket", ex);
        }

        // Best-effort — MyStatus just keeps its Online default if this fails.
        try
        {
            var statuses = await _service.GetStatusesAsync(_session.BaseUrl, _session.Token, [_session.User.Id]);
            if (statuses.FirstOrDefault(s => s.UserId == _session.User.Id) is { } mine)
            {
                MyStatus = ToPresence(mine.Status);
                // Without it, an "away" picked by hand before launch looked
                // automatic: the first touch of the mouse showed the user
                // available until the next status read put it back.
                _myStatusIsManual = mine.Manual;
                LogMyStatus("status read at startup");
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("presence", $"status read at startup failed: {(ex is MattermostServiceException ? ex.Message : ex.GetType().Name)}");
        }

        // Written straight into the table as well as through MyStatus: if the
        // server agrees with the Online default, the property never changes
        // and its handler never runs — and own messages would then be the
        // only ones with no dot at all.
        _presenceByUserId[_session.User.Id] = MyStatus;
        ApplyPresenceToMessages();

        StartPollingLoop();
    }

    /// <summary>
    /// The WebSocket keeps the cache warm in the background; this is what
    /// notices and repaints. Polling a local SQLite read every couple of
    /// seconds is not push-instant, but it's simple, safe, and avoids
    /// building a callback-based FFI push channel for a first cut.
    /// </summary>
    private void StartPollingLoop()
    {
        if (_pollingStarted)
        {
            return;
        }
        _pollingStarted = true;
        _pollingCts = new CancellationTokenSource();
        var cancellationToken = _pollingCts.Token;
        StartUpdateCheckLoop(cancellationToken);

        _ = Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    // Cut short by the return watcher, so coming back is
                    // handled at once rather than at the next tick.
                    await _pollWake.WaitAsync(WindowIsInForeground ? PollInterval : BackgroundPollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var outbox = new List<OutboxItemDto>();
                try
                {
                    outbox = await _service.GetCachedOutboxAsync();
                }
                catch
                {
                    // Transient cache read hiccup — try again next tick.
                }

                if (outbox.Count > 0 && DateTime.UtcNow - _lastOutboxFlushAt >= OutboxFlushInterval)
                {
                    _lastOutboxFlushAt = DateTime.UtcNow;
                    try
                    {
                        // No-op server-side if we're still offline; a genuine
                        // rejection is already dropped from the queue core-side.
                        await _service.FlushOutboxAsync(_session.BaseUrl, _session.Token);
                    }
                    catch
                    {
                        // Still offline — try again at the next flush window.
                    }
                }

                // Each of these three is guarded on its own: an exception nobody
                // expected, escaping from here, would end this loop — and with
                // it every repaint, every notification and every queued
                // message, with nothing on screen to say so.
                try
                {
                    // Back at the keyboard after a while away: tell the server
                    // now rather than at the next minute's report, and re-read
                    // the status shortly after — otherwise the picker stayed
                    // on "away" for up to two minutes after the mouse moved.
                    var now = DateTime.UtcNow;
                    var idleTime = SystemIdle.IdleTime();
                    var isIdle = idleTime is { } idle && idle >= IdleThreshold;
                    var wokeUp = _lastPollTickAt != DateTime.MinValue && now - _lastPollTickAt >= SuspendGap;
                    _lastPollTickAt = now;
                    var cameBack = (_wasIdle || wokeUp) && !isIdle;
                    _wasIdle = isIdle;

                    // Shown away by the server (not by hand) while the mouse
                    // or keyboard has just been used: that is coming back too.
                    // The server can put the user away before this app counts
                    // them idle, and then nothing said otherwise until the
                    // next minute's report. Once per stretch of "away": if
                    // the server still won't move after a whole confirm
                    // window, the minute's reports carry on as usual.
                    var shownAway = MyStatus is PresenceStatus.Away or PresenceStatus.Offline;
                    if (!shownAway)
                    {
                        _awayPushSpent = false;
                    }
                    var watchForReturn = shownAway && !MyStatusMayBeManual && !_awayPushSpent && now >= _comeBackConfirmUntil;
                    var justUsed = idleTime is { } sinceInput && sinceInput < JustUsedInput;
                    var seenByWatcher = Interlocked.Exchange(ref _returnSeenByWatcher, 0) == 1;
                    if (!cameBack && (seenByWatcher || (watchForReturn && justUsed)))
                    {
                        cameBack = true;
                        _awayPushSpent = true;
                    }
                    else if (watchForReturn)
                    {
                        StartReturnWatcher(cancellationToken);
                    }
                    if (cameBack && shownAway && !MyStatusMayBeManual)
                    {
                        await Dispatcher.UIThread.InvokeAsync(ShowBackOptimistically);
                    }

                    if (cameBack || now - _lastActivityReportAt >= ActivityReportInterval)
                    {
                        _lastActivityReportAt = now;
                        await ReportActivityAsync(isIdle);
                    }
                    if (cameBack)
                    {
                        _comeBackConfirmUntil = now + ComeBackConfirmWindow;
                        _nextComeBackCheckAt = now + PresenceRecheckDelay;
                    }
                    else if (isIdle)
                    {
                        _comeBackConfirmUntil = DateTime.MinValue;
                    }

                    // Keep saying so until the server agrees: the first report
                    // can be lost (connection dead after sleep, reconnecting).
                    // Away or offline both still mean "not back yet"; a status
                    // picked by hand is never overridden, so retrying on it
                    // just runs out the window harmlessly.
                    if (now < _comeBackConfirmUntil && now >= _nextComeBackCheckAt)
                    {
                        _nextComeBackCheckAt = now + PresenceRecheckDelay;
                        _lastActivityReportAt = now;
                        await ReportActivityAsync(isIdle: false);
                        _lastPresenceRefreshAt = now;
                        await RefreshPresenceAsync();
                        var status = await Dispatcher.UIThread.InvokeAsync(() => MyStatus);
                        if (status is not (PresenceStatus.Away or PresenceStatus.Offline) || _myStatusIsManual)
                        {
                            _comeBackConfirmUntil = DateTime.MinValue;
                        }
                    }

                    if (DateTime.UtcNow - _lastPresenceRefreshAt >= PresenceRefreshInterval)
                    {
                        _lastPresenceRefreshAt = DateTime.UtcNow;
                        await RefreshPresenceAsync();
                    }

                    // Midnight passed with the app open: yesterday's separators
                    // still read "Aujourd'hui" and would keep doing so until the
                    // list happens to be rebuilt. Only the wording changes — never
                    // which messages carry a separator — so nothing moves.
                    if (DateTime.Today != _dateSeparatorDay)
                    {
                        await Dispatcher.UIThread.InvokeAsync(RefreshDateSeparatorLabels);
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("poll: a periodic task failed", ex);
                }

                try
                {
                    await RefreshChannelBadgesFromCacheAsync();
                }
                catch
                {
                    // Transient cache read hiccup — try again next tick.
                }

                try
                {
                    var (mentions, reactions, resyncs, cacheResets, liveStatuses, renamedTeams) = await _service.GetAndClearNotificationEventsAsync();
                    await ApplyLiveStatusesAsync(liveStatuses);
                    // The team's name is otherwise read only when the channel
                    // list loads: a rename showed up at the next start.
                    if (renamedTeams.FirstOrDefault(t => t.Id == _teamId) is { } renamedTeam)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            _teamUrlName = renamedTeam.Name;
                            TeamName = renamedTeam.DisplayName;
                        });
                    }
                    if (_seenCacheResets is { } seenCacheResets && cacheResets != seenCacheResets)
                    {
                        // Only taken note of once the fetch worked: offline,
                        // the next tick tries again.
                        if (await RefetchAfterCacheResetAsync())
                        {
                            _seenCacheResets = cacheResets;
                        }
                    }
                    else
                    {
                        _seenCacheResets = cacheResets;
                    }
                    if (_seenResyncs is { } seenResyncs && resyncs != seenResyncs)
                    {
                        await CatchUpAfterReconnectAsync();
                    }
                    _seenResyncs = resyncs;
                    if (mentions.Count > 0)
                    {
                        CrashLogger.Write("mentions", $"drained {mentions.Count} mention(s): {string.Join(", ", mentions.Select(m => $"{m.PostId}@{m.ChannelId}"))}, activeChannel={_activeChannelId}, inForeground={WindowIsInForeground}");
                    }
                    // Read once per tick: the status picker writes it on the
                    // UI thread, and one tick should not mix two answers.
                    var myStatus = MyStatus;
                    if (myStatus == PresenceStatus.DoNotDisturb && mentions.Count + reactions.Count > 0)
                    {
                        CrashLogger.Write("mentions", $"do not disturb: {mentions.Count} mention(s) and {reactions.Count} reaction(s) not shown");
                    }
                    foreach (var mention in mentions)
                    {
                        var isAlreadyReading = mention.ChannelId == _activeChannelId && WindowIsInForeground;
                        var isMuted = _loadedChannels.FirstOrDefault(c => c.Id == mention.ChannelId)?.IsMuted ?? false;
                        if (ShouldNotify(isAlreadyReading, isMuted, myStatus))
                        {
                            await RaiseMentionNotificationAsync(mention);
                        }
                    }

                    // Same exemptions, for the same reasons: a reaction
                    // landing in the channel already on screen shows up under
                    // the message on its own, and a muted channel stays quiet
                    // whatever happens in it.
                    foreach (var reaction in reactions)
                    {
                        var isAlreadyReading = reaction.ChannelId == _activeChannelId && WindowIsInForeground;
                        var isMuted = _loadedChannels.FirstOrDefault(c => c.Id == reaction.ChannelId)?.IsMuted ?? false;
                        if (ShouldNotify(isAlreadyReading, isMuted, myStatus))
                        {
                            await RaiseReactionNotificationAsync(reaction);
                        }
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("mentions", ex);
                }

                var channelId = _activeChannelId;
                if (channelId is not null && !IsViewingJumpedMessage)
                {
                    await PollActiveChannelAsync(channelId, outbox);
                }

                // The open thread has its own turn rather than coming after the
                // channel's: it used to be skipped whenever the channel itself
                // had not changed, which is the normal state of a thread left
                // open on a channel other than the selected one.
                if (_openThreadRootId is { } openRootId)
                {
                    await PollOpenThreadAsync(openRootId, outbox);
                }
            }
        });
    }

    /// <summary>
    /// The resync count last seen by the polling loop; null until its first
    /// tick, which only takes note of it.
    /// </summary>
    private long? _seenResyncs;

    /// <summary>The core's cache-reset count last seen by the polling loop; null until its first tick.</summary>
    private long? _seenCacheResets;

    /// <summary>
    /// The core found the cache file damaged and started an empty one,
    /// keeping only the unsent messages. What the window shows stays on
    /// screen, but the cache it repaints from is empty: the channel list,
    /// the open channel and the open thread are fetched again, which fills
    /// it back up. Returns false if that failed (offline, most likely).
    /// </summary>
    private async Task<bool> RefetchAfterCacheResetAsync()
    {
        CrashLogger.Write("poll", "the core replaced a damaged cache: fetching the channels, the open channel and thread again");
        // The new cache starts empty: no channel shows its first message any
        // more. On the UI thread, which every other use of the set is on.
        await Dispatcher.UIThread.InvokeAsync(_channelsAtStart.Clear);
        try
        {
            // The polling loop runs off the UI thread; this repaints the sidebar.
            await Dispatcher.UIThread.InvokeAsync(RefreshFromNetworkAsync);
            if (_openThreadRootId is { } rootId)
            {
                var replies = await _service.GetThreadAsync(_session.BaseUrl, _session.Token, rootId);
                var authorIds = replies.Select(p => p.UserId).Distinct().ToList();
                if (authorIds.Count > 0)
                {
                    await _service.GetUsersAsync(_session.BaseUrl, _session.Token, authorIds);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("poll: refetch after cache reset", ex);
            return false;
        }
    }

    /// <summary>
    /// The live connection dropped and came back (a laptop waking up, a
    /// network change). The core caught up on the channel list and the read
    /// state, but the messages posted meanwhile in the channel on screen
    /// were never sent to this app: the polling loop reads that channel from
    /// the cache, so they stayed missing until the user went to another
    /// channel and back. Fetching the open channel and thread writes them to
    /// the cache, and the next tick repaints from there as usual.
    /// </summary>
    private async Task CatchUpAfterReconnectAsync()
    {
        CrashLogger.Write("poll", "live connection came back: fetching the open channel and thread again");
        try
        {
            if (_activeChannelId is { } channelId)
            {
                var posts = await _service.GetPostsAsync(_session.BaseUrl, _session.Token, channelId);
                await FetchAuthorsAsync(posts);
            }
            if (_openThreadRootId is { } rootId)
            {
                var replies = await _service.GetThreadAsync(_session.BaseUrl, _session.Token, rootId);
                await FetchAuthorsAsync(replies);
            }
        }
        catch (Exception ex)
        {
            // Offline again already, most likely; the next channel switch
            // fetches anyway.
            CrashLogger.Write("poll: catch-up after reconnect", ex);
        }

        async Task FetchAuthorsAsync(List<PostDto> posts)
        {
            var authorIds = posts.Select(p => p.UserId).Distinct().ToList();
            if (authorIds.Count > 0)
            {
                await _service.GetUsersAsync(_session.BaseUrl, _session.Token, authorIds);
            }
        }
    }

    /// <summary>
    /// One tick for the selected channel: who is typing, then whether anything
    /// in it changed — a message, an edit, a reaction, a pin — in which case
    /// the list is repainted from the cache.
    /// </summary>
    private async Task PollActiveChannelAsync(string channelId, List<OutboxItemDto> outbox)
    {
        try
        {
            var typingUserIds = await _service.GetTypingUsersAsync(channelId);
            var typingNames = typingUserIds.Count > 0
                ? (await _service.GetCachedUsersAsync(typingUserIds)).Select(u => u.DisplayName).ToList()
                : [];
            var text = BuildTypingIndicatorText(typingNames);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (channelId == _activeChannelId)
                {
                    TypingIndicatorText = text;
                }
            });
        }
        catch
        {
            // Transient cache read hiccup — try again next tick.
        }

        // Whatever the cache counts as unread in the channel being looked at
        // has been seen. Clearing only when the message list repaints (below)
        // missed everything that never shows in it — a mention in a thread
        // reply, say — and left the badge on the open channel until the user
        // left and came back.
        if (WindowIsInForeground)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (channelId == _activeChannelId)
                {
                    MarkActiveChannelSeen();
                }
            });
        }

        try
        {
            var pendingIds = outbox
                .Where(o => o.ChannelId == channelId && o.RootId is null)
                .OrderBy(o => o.CreatedAt)
                .Select(o => o.LocalId)
                .ToList();

            // Ask what changed before asking for the content. On a
            // 455-message channel the probe is ~0.06 ms against
            // ~2.3 ms and 150 KB for the full read, and on a quiet
            // channel it is the only thing this tick does.
            var (revision, bookmarksStamp) = await _service.GetChannelRevisionAsync(channelId);

            // The bookmark bar has its own stamp, checked before the
            // messages' early return: a bookmark added by a colleague
            // changes nothing in the conversation. Read from the cache only —
            // the core already fetched the list when the event came in.
            var bookmarksMoved = _lastBookmarksStamp is { } seenBookmarks
                ? seenBookmarks.ChannelId != channelId || seenBookmarks.Stamp != bookmarksStamp
                : bookmarksStamp != 0;
            if (channelId == _activeChannelId && bookmarksMoved)
            {
                _lastBookmarksStamp = (channelId, bookmarksStamp);
                var bookmarks = await _service.GetCachedChannelBookmarksAsync(channelId);
                await Dispatcher.UIThread.InvokeAsync(() => PopulateBookmarks(channelId, bookmarks));
            }

            if (channelId == _activeChannelId
                && _lastChannelRevision is { } seen
                && seen.ChannelId == channelId
                && seen.Revision == revision
                && pendingIds.SequenceEqual(_lastRenderedOutboxIds))
            {
                return;
            }

            var posts = await _service.GetCachedPostsAsync(channelId);
            // The very key the list is reconciled with (see RenderKey). This
            // comparison used a shorter "id:edit stamp" key against the list's
            // longer one, so the two could never be equal and the check never
            // once saved a repaint.
            var keys = posts.OrderBy(p => p.CreateAt).Select(RenderKey).ToList();

            if (channelId != _activeChannelId)
            {
                return;
            }
            if (keys.SequenceEqual(_lastRenderedPostKeys) && pendingIds.SequenceEqual(_lastRenderedOutboxIds))
            {
                // Something moved that the screen doesn't show — a re-fetch
                // rewriting the reaction stamps, say. Nothing to repaint.
                _lastChannelRevision = (channelId, revision);
                return;
            }

            var authorIds = posts.Select(p => p.UserId).Distinct();
            var authors = (await _service.GetCachedUsersAsync(authorIds)).ToDictionary(u => u.Id);

            // ObservableCollection mutations must happen on the UI thread;
            // this loop runs on a background thread pool thread throughout.
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (channelId == _activeChannelId)
                {
                    await PopulateMessagesWithOutboxAsync(channelId, posts, authors);
                    // A message arriving live while this channel is
                    // already open has effectively been seen — without
                    // this, the sidebar badge refresh above would show
                    // it as unread until the channel is re-opened.
                    // Only while the window is really in front of the
                    // user, though: the selection survives minimising and
                    // losing focus, and marking the channel read from a
                    // window nobody is looking at (on the server too, where
                    // the phone hears of it) made a message arriving in the
                    // channel the app was left on unread for no one.
                    // MarkActiveChannelSeen covers the way back.
                    if (WindowIsInForeground)
                    {
                        MarkChannelViewed(channelId);
                    }
                }
            });

            // Only now: remembered before the repaint, a failure in it made
            // every later tick see "nothing changed" and skip the retry.
            _lastChannelRevision = (channelId, revision);
        }
        catch
        {
            // Transient cache read hiccup — try again next tick. The
            // fingerprint is forgotten so that the retry actually happens.
            _lastChannelRevision = null;
        }
    }

    /// <summary>One tick for the open thread panel — the same probe-before-read as the channel.</summary>
    private async Task PollOpenThreadAsync(string openRootId, List<OutboxItemDto> outbox)
    {
        try
        {
            var threadRevision = await _service.GetThreadRevisionAsync(openRootId);
            var pendingReplyIds = outbox
                .Where(o => o.RootId == openRootId)
                .OrderBy(o => o.CreatedAt)
                .Select(o => o.LocalId)
                .ToList();

            // The panel is rebuilt on the UI thread, so it is read there too.
            var shownPendingIds = await Dispatcher.UIThread.InvokeAsync(
                () => ThreadReplies.Where(r => r.IsPending).Select(r => r.Id).ToList());
            if (_lastThreadRevision is { } seenThread
                && seenThread.RootId == openRootId
                && seenThread.Revision == threadRevision
                && pendingReplyIds.SequenceEqual(shownPendingIds))
            {
                return;
            }

            var threadPosts = await _service.GetCachedThreadAsync(openRootId);
            if (openRootId != _openThreadRootId || threadPosts.Count == 0)
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (openRootId != _openThreadRootId)
                {
                    return;
                }

                // Compared by what the panel renders — the same key its rows are
                // reconciled with — and not by ids alone: with ids alone, a reply
                // edited or reacted to by someone else never showed in the panel
                // until it was reopened, though the message list had it at once.
                var unchanged = ThreadRootMessage?.Id == threadPosts[0].Id
                    && RenderKey(threadPosts[0]) == _lastRenderedThreadRootKey
                    && threadPosts.Skip(1).Select(RenderKey).SequenceEqual(_lastRenderedThreadKeys)
                    && pendingReplyIds.SequenceEqual(ThreadReplies.Where(r => r.IsPending).Select(r => r.Id));
                if (unchanged)
                {
                    return;
                }
                await PopulateThreadAsync(threadPosts);
                await AppendPendingOutboxAsync(ThreadReplies, threadPosts[0].ChannelId, openRootId);
            });

            _lastThreadRevision = (openRootId, threadRevision);
        }
        catch
        {
            // Transient cache read hiccup — try again next tick.
            _lastThreadRevision = null;
        }
    }

    /// <summary>
    /// Stops the background polling loop — called on logout so the old
    /// session's ViewModel doesn't keep polling (and, worse, flushing the
    /// outbox and drawing tray notifications) forever with a token that no
    /// longer belongs to whoever is using the app next.
    /// </summary>
    private void StopPollingLoop()
    {
        _pollingCts?.Cancel();
        _pollingCts = null;
        _pollingStarted = false;
    }

    /// <summary>
    /// Whether a mention or reaction gets a desktop notification (and its
    /// sound). Not when the user is already reading that channel — the
    /// channel selected *and* the window in front: the selection alone
    /// survives minimising, losing focus and even a restart, and silently
    /// swallowed every message arriving in the channel the app happened to be
    /// left on. Not in a muted channel — the whole point is no notification
    /// for it. And not while the user's status is "do not disturb", as in the
    /// official client: the message is still there, counted as unread and on
    /// the taskbar badge, but nothing pops up or rings. Dropped, not held
    /// back: ending "do not disturb" doesn't replay a burst of old ones.
    /// </summary>
    internal static bool ShouldNotify(bool isAlreadyReading, bool isMuted, PresenceStatus myStatus) =>
        !isAlreadyReading && !isMuted && myStatus != PresenceStatus.DoNotDisturb;

    /// <summary>Resolves an author/channel name for a queued mention and raises NotificationReceived for MainWindow to actually show.</summary>
    private async Task RaiseMentionNotificationAsync(MentionEventDto mention)
    {
        var (authorName, initials) = await NotificationAuthorAsync(mention.AuthorId);
        var title = NotificationTitle(authorName, mention.ChannelId);
        var plain = MessageTextParser.ToPlainText(mention.Message);
        var text = plain.Length > 140 ? TextTruncation.Head(plain, 140) + "…" : plain;

        var badge = NotificationBadgeFor(mention.IsMention, ChannelTypeOf(mention.ChannelId));

        var notification = new DesktopNotification
        {
            Title = title,
            Text = text,
            ChannelId = mention.ChannelId,
            PostId = mention.PostId,
            Badge = badge,
            PlaysSound = badge != NotificationBadge.None || Settings.SoundForAllMessages,
            Sound = Settings.NotificationSound,
            AvatarPath = await NotificationAvatarPathAsync(mention.AuthorId),
            Initials = initials,
            AvatarHex = AvatarColorFor(mention.AuthorId),
        };

        // Ids, never the title: it names who wrote and where, and a log is
        // what gets attached to a bug report.
        CrashLogger.Write("mentions", $"raising NotificationReceived for {mention.PostId}, hasSubscribers={NotificationReceived is not null}");
        await Dispatcher.UIThread.InvokeAsync(() => NotificationReceived?.Invoke(this, notification));
    }

    /// <summary>
    /// The same, for a reaction someone put on one of this user's own
    /// messages. The body quotes the message: a reaction carries no text of
    /// its own, so without the quote the notification wouldn't say which of
    /// your messages was meant.
    /// </summary>
    private async Task RaiseReactionNotificationAsync(ReactionEventDto reaction)
    {
        var (reactorName, initials) = await NotificationAuthorAsync(reaction.UserId);
        var title = NotificationTitle(reactorName, reaction.ChannelId);

        // A server custom emoji stays as its ":shortcode:" here — the
        // notification area shows text only, so its image was never an option.
        var glyph = EmojiShortcodes.ToGlyph(reaction.EmojiName);
        var plain = MessageTextParser.ToPlainText(reaction.Message);
        var excerpt = plain.Length > 100 ? TextTruncation.Head(plain, 100) + "…" : plain;

        // Nothing to quote when the message was only a file or an image.
        var text = excerpt.Length == 0
            ? Loc.S.ReactedToYourMessage(glyph)
            : Loc.S.ReactedToQuote(glyph, excerpt);

        var notification = new DesktopNotification
        {
            Title = title,
            Text = text,
            ChannelId = reaction.ChannelId,
            PostId = reaction.PostId,
            // A reaction is always about the user's own message.
            Badge = NotificationBadgeFor(isMention: true, ChannelTypeOf(reaction.ChannelId)),
            PlaysSound = true,
            Sound = Settings.NotificationSound,
            AvatarPath = await NotificationAvatarPathAsync(reaction.UserId),
            Initials = initials,
            AvatarHex = AvatarColorFor(reaction.UserId),
        };

        CrashLogger.Write("mentions", $"raising a reaction notification for {reaction.PostId}, emoji={reaction.EmojiName}");
        await Dispatcher.UIThread.InvokeAsync(() => NotificationReceived?.Invoke(this, notification));
    }

    /// <summary>
    /// The pastille on a notification's picture. Every private conversation
    /// gets the bubble, group ones included, mention or not: the core flags
    /// mentions, replies in the user's threads and links to their messages,
    /// and the channel type settles the rest without asking it. Anything else
    /// the core flagged gets the "@"; an ordinary message, none.
    /// </summary>
    internal static NotificationBadge NotificationBadgeFor(bool isMention, string? channelType) =>
        channelType is "D" or "G" ? NotificationBadge.Private
        : isMention ? NotificationBadge.Mention
        : NotificationBadge.None;

    private string? ChannelTypeOf(string channelId) =>
        _loadedChannels.FirstOrDefault(c => c.Id == channelId)?.Type;

    /// <summary>
    /// Who a notification is about: their name — falling back to a neutral
    /// word rather than showing a raw user id — and their initials, drawn when
    /// they have no picture.
    /// </summary>
    private async Task<(string Name, string Initials)> NotificationAuthorAsync(string userId)
    {
        try
        {
            var user = (await _service.GetCachedUsersAsync([userId])).FirstOrDefault();
            if (user is not null)
            {
                return (user.DisplayName, user.Initials);
            }
        }
        catch
        {
        }
        return (Loc.S.Someone, "?");
    }

    /// <summary>
    /// The person's profile picture on disk. Usually already cached from
    /// showing their messages; a first download gets a couple of seconds and
    /// no more — a notification without a face beats a late one.
    /// </summary>
    private async Task<string?> NotificationAvatarPathAsync(string userId)
    {
        try
        {
            return await _service.GetUserAvatarPathAsync(_session.BaseUrl, _session.Token, userId)
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            CrashLogger.Write($"notifications: no avatar for {userId}", ex);
            return null;
        }
    }

    /// <summary>
    /// "Name · Channel", or just the name in a DM: a DM's channel label *is*
    /// the other participant's name, so appending it would repeat itself.
    /// </summary>
    private string NotificationTitle(string personName, string channelId)
    {
        var channel = _loadedChannels.FirstOrDefault(c => c.Id == channelId);
        var channelLabel = channel is null || channel.Type == "D" ? null : ChannelDisplayName(channel);
        return channelLabel is null ? personName : $"{personName} · {channelLabel}";
    }

    /// <summary>
    /// Bound to a click on a channel row. Switching is meant to feel instant:
    /// selection updates immediately, the cache (if warm for this channel)
    /// paints right away, and the network refresh happens quietly after.
    /// </summary>
    [RelayCommand]
    private async Task SelectChannelAsync(string channelId)
    {
        if (string.IsNullOrEmpty(channelId))
        {
            return;
        }

        if (channelId == _activeChannelId)
        {
            // Clicking the channel you are already in is the way back to the
            // live conversation after jumping to an older message. Without
            // this the click did nothing at all, and — because the jump flag
            // is what suspends the polling loop's message refresh — the
            // conversation stayed frozen on that older window while its
            // sidebar badge kept counting messages that never appeared.
            // The next poll tick repaints within a few hundred milliseconds.
            ReturnToLiveConversation();
            // A click is proof someone is looking: a mention that arrived
            // while the window wasn't in front (or during a jump to an older
            // message) is still counted on this row, and this early return
            // used to leave it there for good.
            MarkActiveChannelSeen();
            return;
        }

        var channel = _loadedChannels.FirstOrDefault(c => c.Id == channelId);
        if (channel is null)
        {
            return;
        }

        _activeChannelId = channelId;
        Settings.RememberLastChannel(_session.AccountId, channelId);
        ReturnToLiveConversation();
        var jumpsBefore = _jumpCount;
        foreach (var item in Channels.Concat(FavoriteChannels))
        {
            item.IsSelected = item.Id == channelId;
        }
        foreach (var item in DirectMessages.Concat(FavoriteDirectMessages))
        {
            item.IsSelected = item.Id == channelId;
        }
        ShowActiveChannelName(channel);
        TypingIndicatorText = "";
        ErrorMessage = null;
        // Something was waiting here: find out from the server where the
        // reader left off before marking it read, for the "Nouveau" rule.
        var hadUnread = channel.MsgCount < channel.TotalMsgCount || channel.MentionCount > 0;
        _unreadMarkerChannelId = channelId;
        _unreadSince = null;
        MarkChannelViewed(channelId, captureUnreadMarker: hadUnread);
        ComposerFocusRequested?.Invoke(this, EventArgs.Empty);

        IsPinnedPanelOpen = false;
        PinnedMessages.Clear();
        PinnedCount = 0;
        ClearBookmarks();
        ResetChannelFilesPanel();

        var paintedFromCache = await TryPaintMessagesFromCacheAsync(channelId);

        // Not awaited: the header's pin count is peripheral, and making the
        // channel switch itself wait on it would trade a visible delay for
        // information nobody is looking at yet. The bookmark bar likewise.
        _ = RefreshPinnedMessagesAsync(channelId);
        _ = RefreshBookmarksAsync(channelId);

        try
        {
            var posts = await _service.GetPostsAsync(_session.BaseUrl, _session.Token, channelId);
            var authorIds = posts.Select(p => p.UserId).Distinct();
            var authors = (await _service.GetUsersAsync(_session.BaseUrl, _session.Token, authorIds))
                .ToDictionary(u => u.Id);

            // The user may have already clicked away to another channel while this was in flight
            // — or jumped to a message (a search result clicked straight away): repainting the
            // latest page and scrolling to the end then threw the view off the message just
            // opened. The jump painted the list itself; the polling loop keeps it current.
            if (channelId == _activeChannelId && jumpsBefore == _jumpCount)
            {
                var shown = await WithCachedHistoryAsync(channelId, posts, authors);
                // Usually the cache already painted this very list and it is
                // only updated where it stands: scrolling again then would
                // yank back down a reader who has started scrolling up.
                if (await PopulateMessagesWithOutboxAsync(channelId, shown, authors))
                {
                    ScrollMessagesToEndRequested?.Invoke(this, EventArgs.Empty);
                }
                await RefreshChannelStartAsync(channelId);
            }
        }
        catch (MattermostServiceException ex)
        {
            if (!paintedFromCache && channelId == _activeChannelId)
            {
                ErrorMessage = ex.Message;
            }
        }
    }

    /// <summary>
    /// Bound to "Envoyer un message" in a message's avatar popover — opens
    /// (or resolves the existing) 1:1 DM with that author and switches to
    /// it. The server call is idempotent (returns the existing channel if
    /// one's already there), so this doesn't need to check first.
    /// </summary>
    [RelayCommand]
    private async Task OpenDirectMessageWithAsync(string userId)
    {
        if (string.IsNullOrEmpty(userId) || userId == _session.User.Id)
        {
            return;
        }

        ChannelDto channel;
        try
        {
            channel = await _service.OpenDirectMessageAsync(_session.BaseUrl, _session.Token, _session.User.Id, userId);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        if (_loadedChannels.All(c => c.Id != channel.Id))
        {
            _loadedChannels.Add(channel);
        }

        // A brand-new DM's own display_name is useless (see
        // PopulateDirectMessagesAsync's doc comment) — resolve the real one
        // straight from the already-known author, rather than waiting for
        // the next full channel refresh to populate it.
        var user = (await _service.GetCachedUsersAsync([userId])).FirstOrDefault();
        if (user is not null)
        {
            _dmDisplayNames[channel.Id] = user.DisplayName;
        }

        await SelectChannelAsync(channel.Id);
    }

    /// <summary>Bound to a message's "X réponses" link. Same cache-first-then-network shape as everything else here.</summary>
    [RelayCommand]
    private async Task OpenThreadAsync(string rootId)
    {
        if (string.IsNullOrEmpty(rootId))
        {
            return;
        }

        _openThreadRootId = rootId;
        // Opened from a message of the selected channel; PopulateThreadAsync
        // confirms it from the thread's own posts once they are in.
        _openThreadChannelId = _activeChannelId;
        IsThreadOpen = true;
        ThreadComposerFocusRequested?.Invoke(this, EventArgs.Empty);
        ThreadRootMessage = null;
        ThreadReplies.Clear();
        _lastRenderedThreadKeys = [];
        _lastRenderedThreadRootKey = "";

        var paintedFromCache = await TryPaintThreadFromCacheAsync(rootId);

        try
        {
            var posts = await _service.GetThreadAsync(_session.BaseUrl, _session.Token, rootId);
            // Empty means the root was deleted (or otherwise no longer
            // available) server-side — nothing to paint over whatever the
            // cache already showed (or the empty panel, if it didn't).
            if (rootId == _openThreadRootId && posts.Count > 0)
            {
                await PopulateThreadAsync(posts);
                await AppendPendingOutboxAsync(ThreadReplies, posts[0].ChannelId, rootId);
            }
        }
        catch (MattermostServiceException ex)
        {
            if (!paintedFromCache && rootId == _openThreadRootId)
            {
                ErrorMessage = ex.Message;
            }
        }
    }

    /// <summary>
    /// Bound to the main composer's send button / Enter key — doubles as
    /// "save" when the composer is currently loaded with an edit (see
    /// StartEditMessage) rather than a new message.
    /// </summary>
    [RelayCommand]
    private async Task SendMessageAsync()
    {
        var channelId = _activeChannelId;
        if (channelId is null)
        {
            return;
        }

        // Writing into a conversation means you are back in the present, so
        // stop suspending the live refresh even if you got here by jumping
        // to an older message.
        ReturnToLiveConversation();

        if (_editingMessageId is { } editingId)
        {
            var editedText = ComposeText.Trim();
            if (editedText.Length == 0)
            {
                return;
            }
            try
            {
                var updated = await _service.EditMessageAsync(_session.BaseUrl, _session.Token, editingId, editedText);
                ApplyEditedTextEverywhere(editingId, updated.Message);
                ClearIsBeingEdited(editingId);
                _editingMessageId = null;
                IsEditingMessage = false;
                ComposeText = "";
            }
            catch (MattermostServiceException ex)
            {
                // Left in edit mode on failure — ComposeText keeps the edit, the user can just retry.
                ErrorMessage = ex.Message;
            }
            return;
        }

        if (ComposeText.Trim().Length == 0 && PendingAttachments.Count == 0)
        {
            return;
        }

        var attachments = PendingAttachments.ToList();
        if (await UploadNotedAttachmentsAsync(channelId, attachments) is not { } fileIds)
        {
            return;
        }
        // Read after the uploads: whatever was typed while they ran goes out too.
        var text = ComposeText.Trim();
        ComposeText = "";
        PendingAttachments.Clear();
        if (!await SendAsync(channelId, rootId: null, text, fileIds))
        {
            ComposeText = TextBackInComposer(ComposeText, text);
            RestoreAttachments(PendingAttachments, attachments);
        }
    }

    /// <summary>
    /// What a composer holds once a message the server refused is handed back
    /// to it. The composer is emptied the moment Send is pressed, so without
    /// this a refusal (too long, no permission to post there) cost the user
    /// everything they had typed. Whatever was typed since goes after it, not
    /// over it.
    /// </summary>
    private static string TextBackInComposer(string typedSince, string refused) =>
        typedSince.Length == 0 ? refused : refused + "\n" + typedSince;

    private static void RestoreAttachments(ObservableCollection<PendingAttachmentItem> target, List<PendingAttachmentItem> refused)
    {
        // The files are already uploaded and unattached, so they can simply go out with the next attempt.
        foreach (var attachment in refused)
        {
            if (!target.Contains(attachment))
            {
                target.Add(attachment);
            }
        }
    }

    /// <summary>Bound to the thread panel's reply composer send button / Enter key.</summary>
    [RelayCommand]
    private async Task SendThreadReplyAsync()
    {
        // The thread's own channel, not the selected one: the panel stays open
        // when another channel is picked, and a reply sent with the wrong
        // channel next to this thread's root is refused by the server
        // ("invalid ChannelId for RootId") — after the text had been cleared.
        var channelId = _openThreadChannelId ?? _activeChannelId;
        var rootId = _openThreadRootId;
        if (channelId is null || rootId is null || (ThreadComposeText.Trim().Length == 0 && ThreadPendingAttachments.Count == 0))
        {
            return;
        }

        var attachments = ThreadPendingAttachments.ToList();
        if (await UploadNotedAttachmentsAsync(channelId, attachments) is not { } fileIds)
        {
            return;
        }
        var text = ThreadComposeText.Trim();
        ThreadComposeText = "";
        ThreadPendingAttachments.Clear();
        if (!await SendAsync(channelId, rootId, text, fileIds))
        {
            ThreadComposeText = TextBackInComposer(ThreadComposeText, text);
            RestoreAttachments(ThreadPendingAttachments, attachments);
        }
    }

    /// <summary>Bound to the main composer's paperclip button.</summary>
    [RelayCommand]
    private Task AttachFileAsync() => AttachFilesAsync(PendingAttachments);

    /// <summary>Bound to the thread reply composer's paperclip button.</summary>
    [RelayCommand]
    private Task AttachThreadFileAsync() => AttachFilesAsync(ThreadPendingAttachments);

    [RelayCommand]
    private void RemovePendingAttachment(PendingAttachmentItem item) => PendingAttachments.Remove(item);

    [RelayCommand]
    private void RemoveThreadPendingAttachment(PendingAttachmentItem item) => ThreadPendingAttachments.Remove(item);

    /// <summary>
    /// Opens the platform file picker (via the code-behind-supplied
    /// callback) and uploads whatever was chosen right away — before the
    /// message itself is sent — so the eventual send is usually just
    /// attaching an id that already exists server-side, not waiting on the
    /// upload too.
    /// </summary>
    private async Task AttachFilesAsync(ObservableCollection<PendingAttachmentItem> target)
    {
        var channelId = ReferenceEquals(target, ThreadPendingAttachments) ? _openThreadChannelId ?? _activeChannelId : _activeChannelId;
        if (channelId is null || PickFilesAsync is null)
        {
            return;
        }

        IReadOnlyList<string> paths;
        try
        {
            paths = await PickFilesAsync();
        }
        catch
        {
            return;
        }

        await UploadAttachmentsAsync(channelId, paths, target);
    }

    /// <summary>
    /// Files pasted into a composer (an image from a screenshot, or files
    /// copied in the file explorer) — attached exactly as if they had been
    /// picked with that composer's paperclip button.
    /// </summary>
    public async Task AttachPastedFilesAsync(IReadOnlyList<string> paths, bool isThread)
    {
        if ((isThread ? _openThreadChannelId ?? _activeChannelId : _activeChannelId) is not { } channelId)
        {
            return;
        }
        await UploadAttachmentsAsync(channelId, paths, isThread ? ThreadPendingAttachments : PendingAttachments);
    }

    /// <summary>
    /// Files dropped on the window: only noted in the composer, not uploaded.
    /// A drop can land anywhere — the sidebar, the settings, a channel picked
    /// by mistake — and an upload leaves the file on the server even when
    /// the chip is removed and nothing is sent. The upload waits for Send
    /// (see <see cref="UploadNotedAttachmentsAsync"/>).
    /// </summary>
    public void NoteDroppedFiles(IReadOnlyList<string> paths, bool isThread)
    {
        if ((isThread ? _openThreadChannelId ?? _activeChannelId : _activeChannelId) is null)
        {
            return;
        }
        var target = isThread ? ThreadPendingAttachments : PendingAttachments;
        foreach (var path in paths)
        {
            if (!target.Any(a => a.FileId is null && string.Equals(a.LocalPath, path, StringComparison.OrdinalIgnoreCase)))
            {
                target.Add(new PendingAttachmentItem { LocalPath = path, FileName = Path.GetFileName(path) });
            }
        }
    }

    /// <summary>
    /// Gets every file among <paramref name="attachments"/> onto the server
    /// and returns the file ids to send: waits for picked or pasted files
    /// still uploading, and uploads the noted (dropped) ones now, to the
    /// channel the message is going to. Null when an upload failed: the error
    /// is shown and the message isn't sent, the composer keeping its text and
    /// its files. An item is uploaded once — a retry after a failure only
    /// sends the ones left.
    /// </summary>
    private async Task<List<string>?> UploadNotedAttachmentsAsync(string channelId, List<PendingAttachmentItem> attachments)
    {
        if (_uploadingForSend)
        {
            return null;
        }
        _uploadingForSend = true;
        try
        {
            foreach (var attachment in attachments.Where(a => a.FileId is null && a.LocalPath is not null))
            {
                if (!await EnsureUploadedAsync(channelId, attachment))
                {
                    return null;
                }
            }
            return attachments.Where(a => a.FileId is not null).Select(a => a.FileId!).ToList();
        }
        finally
        {
            _uploadingForSend = false;
        }
    }

    /// <summary>Set while a send waits for its files, so a second Enter doesn't send the message twice.</summary>
    private bool _uploadingForSend;

    /// <summary>
    /// Picked or pasted files: each shows in the composer at once, then they
    /// upload one at a time, each with its progress bar. One that fails goes
    /// away again, its error shown; one removed by the user before its turn
    /// isn't uploaded at all. Returns once every upload is over, so the
    /// caller can delete a pasted image's temporary copy.
    /// </summary>
    private async Task UploadAttachmentsAsync(string channelId, IReadOnlyList<string> paths, ObservableCollection<PendingAttachmentItem> target)
    {
        var items = paths.Select(path => new PendingAttachmentItem { LocalPath = path, FileName = Path.GetFileName(path) }).ToList();
        foreach (var item in items)
        {
            target.Add(item);
        }
        foreach (var item in items)
        {
            if (!target.Contains(item))
            {
                continue;
            }
            if (!await EnsureUploadedAsync(channelId, item))
            {
                target.Remove(item);
            }
        }
    }

    /// <summary>
    /// The file's upload, started now unless it already has been (by the
    /// paste that added it, or by Send pressed meanwhile): everyone waits on
    /// the same one. True once the file is on the server.
    /// </summary>
    private Task<bool> EnsureUploadedAsync(string channelId, PendingAttachmentItem item)
    {
        if (item.FileId is not null)
        {
            return Task.FromResult(true);
        }
        if (item.LocalPath is null)
        {
            return Task.FromResult(false);
        }
        return item.Upload ??= UploadWithProgressAsync(channelId, item);
    }

    /// <summary>How often a running upload's progress is asked of the core.</summary>
    private static readonly TimeSpan UploadProgressInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Uploads one file under an id of its own, asking the core how far it
    /// has got every <see cref="UploadProgressInterval"/> while it runs (the
    /// core can't call back, see upload_progress.rs).
    ///
    /// The bar shows the share of the file handed to the network. Once all of
    /// it is, the chip says "Finalisation…" until the server answers (see
    /// <see cref="PendingAttachmentItem.IsFinishing"/>): measured on the
    /// user's server on 2026-12-15, the bytes left in 0.1 s and the server
    /// took 4 s more on its own, a time the bar used to spend frozen. On a
    /// slow connection the operating system still holds some bytes when the
    /// count is complete (up to 1.3 MB against a slow local server), so the
    /// word is "finishing", not "processing": it covers both.
    /// </summary>
    private async Task<bool> UploadWithProgressAsync(string channelId, PendingAttachmentItem item)
    {
        var uploadId = Guid.NewGuid().ToString("N");
        item.Progress = 0;
        item.IsUploading = true;
        try
        {
            var upload = _service.UploadFileAsync(_session.BaseUrl, _session.Token, channelId, item.LocalPath!, uploadId);
            while (await Task.WhenAny(upload, Task.Delay(UploadProgressInterval)) != upload)
            {
                try
                {
                    if (await _service.GetUploadProgressAsync(uploadId) is { Total: > 0 } progress)
                    {
                        item.Progress = Math.Min(1, (double)progress.Sent / progress.Total);
                        if (progress.Sent >= progress.Total && !item.IsFinishing)
                        {
                            item.IsBarAnimated = !Settings.PerformanceMode;
                            item.IsFinishing = true;
                        }
                    }
                }
                catch (MattermostServiceException)
                {
                    // Only the bar is affected: it stays where it was.
                }
            }
            item.FileId = (await upload).Id;
            return true;
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            item.Upload = null;
            return false;
        }
        finally
        {
            item.IsUploading = false;
            item.IsFinishing = false;
            item.IsBarAnimated = false;
        }
    }

    /// <summary>
    /// Fires the send at the core, which either posts it right away or
    /// queues it in the offline outbox — either way this repaints
    /// immediately from the cache rather than waiting for the next
    /// 2-second poll tick, so a pending bubble (or the confirmed post)
    /// shows up instantly. A genuine server-side rejection (not a
    /// connectivity failure) surfaces as a real error instead.
    /// </summary>
    /// <returns>False when the server refused the message: the caller hands the text back to the composer.</returns>
    private async Task<bool> SendAsync(string channelId, string? rootId, string message, IReadOnlyList<string>? fileIds = null)
    {
        var localId = "local-" + Guid.NewGuid().ToString("N");
        var accepted = true;
        try
        {
            await _service.SendMessageAsync(_session.BaseUrl, _session.Token, channelId, rootId, localId, message, fileIds);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            accepted = false;
        }

        if (rootId is null && channelId == _activeChannelId)
        {
            await TryPaintMessagesFromCacheAsync(channelId);
            ScrollMessagesToEndRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (rootId is not null && rootId == _openThreadRootId)
        {
            await TryPaintThreadFromCacheAsync(rootId);
        }
        return accepted;
    }

    /// <summary>
    /// Bound to the up-arrow key in the (empty) main composer — the same
    /// shortcut the official client uses to jump straight into editing the
    /// last thing you sent, without hunting for it in the list.
    /// </summary>
    public void EditLastOwnMessage()
    {
        for (var i = Messages.Count - 1; i >= 0; i--)
        {
            if (Messages[i].IsMine && !Messages[i].IsPending)
            {
                StartEditMessage(Messages[i]);
                return;
            }
        }
    }

    /// <summary>Loaded into the composer while editing — see StartEditMessage.</summary>
    [ObservableProperty]
    public partial bool IsEditingMessage { get; set; }

    private string? _editingMessageId;

    /// <summary>
    /// Loads a message into the main composer for editing, in place of
    /// typing a new one — SendMessageCommand notices IsEditingMessage and
    /// saves instead of sending. Editing happens in the composer rather
    /// than inline in the conversation on purpose: an inline edit box used
    /// to change that row's height, and with the message list virtualized,
    /// that visibly jumped/scrolled the whole conversation the moment you
    /// clicked "modifier".
    /// </summary>
    [RelayCommand]
    private void StartEditMessage(MessageItem item)
    {
        if (!item.IsMine)
        {
            return;
        }
        CancelEditMessage();
        _editingMessageId = item.Id;
        IsEditingMessage = true;
        ComposeText = item.Text;
        item.IsBeingEdited = true;
        EditComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CancelEditMessage()
    {
        if (_editingMessageId is { } id)
        {
            ClearIsBeingEdited(id);
        }
        _editingMessageId = null;
        IsEditingMessage = false;
        ComposeText = "";
    }

    /// <summary>A reply shows both inline in the main list and in the thread panel, each its own separate MessageItem for the same post — this touches whichever of those exist, not just one.</summary>
    private void ApplyEditedTextEverywhere(string postId, string newText)
    {
        MessageRowsChanging?.Invoke(this, EventArgs.Empty);
        if (Messages.FirstOrDefault(m => m.Id == postId) is { } inMain)
        {
            inMain.ApplyEditedText(newText);
        }
        if (ThreadReplies.FirstOrDefault(m => m.Id == postId) is { } inThread)
        {
            inThread.ApplyEditedText(newText);
        }
        if (ThreadRootMessage?.Id == postId)
        {
            ThreadRootMessage.ApplyEditedText(newText);
        }
    }

    private void ClearIsBeingEdited(string postId)
    {
        if (Messages.FirstOrDefault(m => m.Id == postId) is { } inMain)
        {
            inMain.IsBeingEdited = false;
        }
        if (ThreadReplies.FirstOrDefault(m => m.Id == postId) is { } inThread)
        {
            inThread.IsBeingEdited = false;
        }
        if (ThreadRootMessage?.Id == postId)
        {
            ThreadRootMessage.IsBeingEdited = false;
        }
    }

    /// <summary>The message a delete is about to be confirmed for — set by RequestDeleteMessage, read by the confirmation panel.</summary>
    [ObservableProperty]
    public partial bool IsDeleteConfirmOpen { get; set; }

    private MessageItem? _pendingDeleteMessage;

    [RelayCommand]
    private void RequestDeleteMessage(MessageItem item)
    {
        if (!item.IsMine)
        {
            return;
        }
        _pendingDeleteMessage = item;
        IsDeleteConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteMessage()
    {
        _pendingDeleteMessage = null;
        IsDeleteConfirmOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmDeleteMessageAsync()
    {
        var item = _pendingDeleteMessage;
        _pendingDeleteMessage = null;
        IsDeleteConfirmOpen = false;
        if (item is null)
        {
            return;
        }

        try
        {
            await _service.DeleteMessageAsync(_session.BaseUrl, _session.Token, item.Id);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        if (_editingMessageId == item.Id)
        {
            // Nothing left to save the composer's edit onto.
            _editingMessageId = null;
            IsEditingMessage = false;
            ComposeText = "";
        }

        // A reply shows both inline in the main list and in the thread
        // panel — each holds its own separate MessageItem instance for the
        // same underlying post, so this removes by id from both rather than
        // just the one instance that was actually clicked.
        if (Messages.FirstOrDefault(m => m.Id == item.Id) is { } inMain)
        {
            Messages.Remove(inMain);
        }
        if (ThreadReplies.FirstOrDefault(m => m.Id == item.Id) is { } inThread)
        {
            ThreadReplies.Remove(inThread);
        }
        if (ThreadRootMessage?.Id == item.Id)
        {
            // The rest of the thread has nothing to attach to any more.
            CloseThread();
        }
    }

    /// <summary>Open while there's an @mention query in flight or with results to show — see MentionPopupIsForThread for which composer it belongs to.</summary>
    [ObservableProperty]
    public partial bool IsMentionPopupOpen { get; set; }

    [ObservableProperty]
    public partial int MentionSelectedIndex { get; set; }

    /// <summary>True while the open popup belongs to the thread reply composer rather than the main one — only one composer is ever focused at a time, so this is what tells the two popup regions in XAML apart.</summary>
    [ObservableProperty]
    public partial bool MentionPopupIsForThread { get; set; }

    public bool IsMainMentionPopupOpen => IsMentionPopupOpen && !MentionPopupIsForThread;
    public bool IsThreadMentionPopupOpen => IsMentionPopupOpen && MentionPopupIsForThread;

    partial void OnIsMentionPopupOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMainMentionPopupOpen));
        OnPropertyChanged(nameof(IsThreadMentionPopupOpen));
    }

    partial void OnMentionPopupIsForThreadChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMainMentionPopupOpen));
        OnPropertyChanged(nameof(IsThreadMentionPopupOpen));
    }

    partial void OnMentionSelectedIndexChanged(int value)
    {
        for (var i = 0; i < MentionSuggestions.Count; i++)
        {
            MentionSuggestions[i].IsSelected = i == value;
        }
    }

    private CancellationTokenSource? _mentionSearchCts;

    /// <summary>
    /// Called by MainWindow's code-behind whenever the composer's text or
    /// caret moves in or out of an "@partial" token (see
    /// MentionTextHelper.TryGetMentionQuery) — searches the active
    /// channel's members matching query and populates MentionSuggestions.
    /// A cancellation token guards against an earlier, slower search
    /// resolving after a newer one and clobbering its (more current) results.
    /// </summary>
    public async Task UpdateMentionSuggestionsAsync(string query, bool isThread)
    {
        _mentionSearchCts?.Cancel();
        if (_activeChannelId is not { } channelId)
        {
            CloseMentionPopup();
            return;
        }
        var cts = new CancellationTokenSource();
        _mentionSearchCts = cts;
        MentionPopupIsForThread = isThread;

        List<UserDto> results;
        try
        {
            results = await _service.SearchUsersAsync(_session.BaseUrl, _session.Token, channelId, query);
        }
        catch (MattermostServiceException)
        {
            // Best-effort — a transient failure just means no suggestions this keystroke, not a disruption to typing.
            return;
        }

        if (cts.IsCancellationRequested)
        {
            return;
        }

        MentionSuggestions.Clear();
        foreach (var user in results.Take(8))
        {
            MentionSuggestions.Add(new MentionSuggestionItem
            {
                UserId = user.Id,
                Username = user.Username,
                DisplayName = user.DisplayName,
                Initials = user.Initials,
                AvatarHex = AvatarColorFor(user.Id),
            });
        }
        MentionSelectedIndex = 0;
        IsMentionPopupOpen = MentionSuggestions.Count > 0;
    }

    public void CloseMentionPopup()
    {
        _mentionSearchCts?.Cancel();
        IsMentionPopupOpen = false;
        MentionSuggestions.Clear();
    }

    public void MoveMentionSelection(int delta)
    {
        if (MentionSuggestions.Count == 0)
        {
            return;
        }
        var next = (MentionSelectedIndex + delta + MentionSuggestions.Count) % MentionSuggestions.Count;
        MentionSelectedIndex = next;
    }

    /// <summary>Enter/Tab while the popup is open accepts whichever row the arrow keys last highlighted.</summary>
    public void AcceptSelectedMentionSuggestion()
    {
        if (MentionSelectedIndex < 0 || MentionSelectedIndex >= MentionSuggestions.Count)
        {
            CloseMentionPopup();
            return;
        }
        PickMentionSuggestion(MentionSuggestions[MentionSelectedIndex]);
    }

    [RelayCommand]
    private void PickMentionSuggestion(MentionSuggestionItem item)
    {
        MentionSuggestionAccepted?.Invoke(this, item.Username);
        CloseMentionPopup();
    }

    [RelayCommand]
    private void ToggleChannelsSection() => IsChannelsSectionExpanded = !IsChannelsSectionExpanded;

    // Persisted as they change rather than at close: these survive a crash
    // that way, and AppSettings saves itself on every property change.
    partial void OnIsFavoritesSectionExpandedChanged(bool value)
    {
        Settings.FavoritesExpanded = value;
        OnPropertyChanged(nameof(ShowFavoritesList));
    }

    partial void OnIsChannelsSectionExpandedChanged(bool value)
    {
        Settings.ChannelsExpanded = value;
        OnPropertyChanged(nameof(ShowChannelsList));
    }

    partial void OnIsDirectMessagesSectionExpandedChanged(bool value)
    {
        Settings.DirectMessagesExpanded = value;
        OnPropertyChanged(nameof(ShowDirectMessagesList));
    }

    partial void OnSidebarFilterChanged(string value)
    {
        foreach (var item in SidebarItems())
        {
            item.IsFilteredOut = !MatchesSidebarFilter(item);
        }
    }

    // Lists are rebuilt on every refresh; rows arriving while a filter is
    // typed must come in already filtered, not flash up unfiltered.
    private void OnSidebarListChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is null)
        {
            return;
        }
        foreach (IChannelListItem item in e.NewItems)
        {
            item.IsFilteredOut = !MatchesSidebarFilter(item);
        }
    }

    private IEnumerable<IChannelListItem> SidebarItems() =>
        FavoriteChannels.Cast<IChannelListItem>()
            .Concat(FavoriteDirectMessages)
            .Concat(Channels)
            .Concat(DirectMessages);

    /// <summary>Case- and accent-insensitive, on the shown name and on the real one behind an alias.</summary>
    private bool MatchesSidebarFilter(IChannelListItem item)
    {
        var query = SidebarFilter.Trim();
        if (query.Length == 0)
        {
            return true;
        }
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        return compare.IndexOf(item.ShownName, query, options) >= 0
            || compare.IndexOf(item.OriginalName, query, options) >= 0;
    }

    /// <summary>Enter in the filter box: open the first row still showing, in sidebar order, and clear the filter.</summary>
    [RelayCommand]
    private void OpenFirstSidebarMatch()
    {
        var first = SidebarItems().FirstOrDefault(i => !i.IsFilteredOut);
        if (first is null)
        {
            return;
        }
        SidebarFilter = "";
        SelectChannelCommand.Execute(first.Id);
    }

    [RelayCommand]
    private void ToggleDirectMessagesSection() => IsDirectMessagesSectionExpanded = !IsDirectMessagesSectionExpanded;

    [RelayCommand]
    private void ToggleFavoritesSection() => IsFavoritesSectionExpanded = !IsFavoritesSectionExpanded;

    /// <summary>
    /// Called from MainWindow's code-behind when a channel/DM row is
    /// dragged onto the Favoris zone (isFavorite: true) or back onto the
    /// regular Canaux/Messages privés zone (isFavorite: false) — drag-and-drop
    /// replaced the earlier star-button toggle, which is why this takes an
    /// explicit target state rather than flipping the current one.
    /// </summary>
    public async Task SetFavoriteAsync(string channelId, bool isFavorite)
    {
        if (_favoriteChannelIds.Contains(channelId) == isFavorite)
        {
            return;
        }

        try
        {
            await _service.SetFavoriteAsync(_session.BaseUrl, _session.Token, _session.User.Id, channelId, isFavorite);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        if (isFavorite)
        {
            _favoriteChannelIds.Add(channelId);
        }
        else
        {
            _favoriteChannelIds.Remove(channelId);
        }

        // A cheap local repaint from what's already loaded — no network round trip needed.
        var visibleChannels = VisibleChannelsSorted(_loadedChannels);
        PopulateChannels(visibleChannels, _activeChannelId ?? "");
        await PopulateDirectMessagesAsync(_loadedChannels, allowNetwork: false);
    }

    /// <summary>
    /// Called from MainWindow's code-behind after a row is dropped at a chosen place in
    /// Favoris — moves the dragged item to sit right before/after the drop
    /// target, in whichever of FavoriteChannels/FavoriteDirectMessages both
    /// ids actually belong to (dragging a channel onto a DM row, or vice
    /// versa, is simply a no-op). The resulting order is saved locally,
    /// since Mattermost's favorite preference is just a set with no order
    /// of its own.
    /// </summary>
    internal void ReorderFavorite(string draggedId, string targetId, bool placeAfter)
    {
        if (draggedId == targetId)
        {
            return;
        }

        var moved = MoveWithinCollection(FavoriteChannels, draggedId, targetId, placeAfter)
            || MoveWithinCollection(FavoriteDirectMessages, draggedId, targetId, placeAfter);
        if (!moved)
        {
            return;
        }

        // Setting this triggers an automatic save via the Settings.PropertyChanged hook in the constructor.
        Settings.FavoriteOrder = FavoriteChannels.Select(c => c.Id)
            .Concat(FavoriteDirectMessages.Select(d => d.Id))
            .ToList();
    }

    private static bool MoveWithinCollection<T>(ObservableCollection<T> collection, string draggedId, string targetId, bool placeAfter)
        where T : IChannelListItem
    {
        var draggedIndex = IndexOfId(collection, draggedId);
        var targetIndex = IndexOfId(collection, targetId);
        if (draggedIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var item = collection[draggedIndex];
        collection.RemoveAt(draggedIndex);

        // The target may have shifted left by one now that the dragged item is gone.
        var adjustedTargetIndex = IndexOfId(collection, targetId);
        var insertIndex = Math.Clamp(placeAfter ? adjustedTargetIndex + 1 : adjustedTargetIndex, 0, collection.Count);
        collection.Insert(insertIndex, item);
        return true;
    }

    private static int IndexOfId<T>(ObservableCollection<T> collection, string id) where T : IChannelListItem
    {
        for (var i = 0; i < collection.Count; i++)
        {
            if (collection[i].Id == id)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Favorites follow Settings.FavoriteOrder; anything not yet in that list keeps its natural (display-name/recency) order, appended at the end — OrderBy is a stable sort, so ties preserve input order.</summary>
    private IEnumerable<T> OrderByFavoritePosition<T>(List<T> favorites) where T : IChannelListItem
    {
        var order = Settings.FavoriteOrder;
        return favorites.OrderBy(item =>
        {
            var index = order.IndexOf(item.Id);
            return index < 0 ? int.MaxValue : index;
        });
    }

    /// <summary>
    /// The settings live in a window of their own (SettingsWindow), which the
    /// main window opens — or, if it is already open somewhere behind, brings
    /// back to the front — whenever this is raised.
    /// </summary>
    public event EventHandler? SettingsRequested;

    [RelayCommand]
    private void OpenSettings()
    {
        IsSettingsOpen = true;
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    [RelayCommand]
    private void ToggleStatusPicker() => IsStatusPickerOpen = !IsStatusPickerOpen;

    [RelayCommand]
    private void CloseStatusPicker() => IsStatusPickerOpen = false;

    /// <summary>
    /// Bound to each option in the status picker — <paramref name="status"/>
    /// is one of Mattermost's own status strings ("online"/"away"/"dnd"/
    /// "offline"), so no extra mapping is needed at the call site. Updates
    /// locally right away rather than waiting on the network round trip —
    /// presence is a low-stakes, purely cosmetic value, and an optimistic
    /// update reads as instant the same way the official client's does.
    /// </summary>
    [RelayCommand]
    private async Task SetStatusAsync(string status)
    {
        IsStatusPickerOpen = false;
        _lastStatusPickedAt = DateTime.UtcNow;
        // The server keeps any status set this way, "online" included,
        // over activity reports.
        _myStatusIsManual = true;
        _myStatusManualUnknown = false;
        MyStatus = status switch
        {
            "online" => PresenceStatus.Online,
            "away" => PresenceStatus.Away,
            "dnd" => PresenceStatus.DoNotDisturb,
            _ => PresenceStatus.Offline,
        };
        LogMyStatus("the status menu");
        try
        {
            await _service.SetStatusAsync(_session.BaseUrl, _session.Token, _session.User.Id, status);
        }
        catch (MattermostServiceException)
        {
            // Best-effort — the local UI already reflects the choice; a
            // failed round trip just means it could revert to the server's
            // idea of the status next time presence is refreshed.
        }
    }

    /// <summary>Clears the remembered session — MainWindow's code-behind takes it from here (fresh login screen, closes this window).</summary>
    [RelayCommand]
    private async Task LogOutAsync()
    {
        if (SessionStore.LoadAll().Servers.Count > 1)
        {
            // Other servers stay: signing out of this one removes it, and its
            // data goes once the server has been told.
            await SignOutForRemovalAsync();
        }
        else
        {
            await EndSessionAsync();
            // Not awaited: the sign-in screen shouldn't wait on a server that may
            // be unreachable — signing out offline still forgets the session here.
            _ = EndSessionOnServerAsync(_session.BaseUrl, _session.Token);
        }
        LoggedOut?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Signing out used to only make this app forget the token: a copy of it
    /// stayed good on the server until it expired on its own. Called once
    /// nothing here uses the token any more — no polling, no live connection.
    /// </summary>
    private async Task EndSessionOnServerAsync(string baseUrl, string token)
    {
        try
        {
            await _service.LogoutAsync(baseUrl, token);
        }
        catch (MattermostServiceException ex)
        {
            CrashLogger.Write("logout", $"the server could not be told; the token stays valid until it expires: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops everything a session leaves running and forgets the saved
    /// sign-in: the polling loop (which would go on flushing the outbox and
    /// drawing notifications with a token nobody owns any more), the live
    /// connection, and the listener for a refused session — a static event
    /// would otherwise keep this whole view model alive, with its image
    /// caches, for as long as the app runs.
    /// </summary>
    private async Task EndSessionAsync()
    {
        Detach();
        try
        {
            await _service.StopWebSocketAsync();
        }
        catch (MattermostServiceException)
        {
            // Best-effort — worst case the old connection lingers until it
            // drops on its own; nothing else depends on this succeeding.
        }
    }

    /// <summary>
    /// Lets go of this server without signing out of it — another saved
    /// server is about to be shown. The polling loop stops and the static
    /// events let go of this view model (they would otherwise keep it alive,
    /// with its image caches, for as long as the app runs); the live
    /// connection stays up, and a <see cref="BackgroundAccount"/> takes over
    /// its notifications.
    /// </summary>
    public void Detach()
    {
        MattermostService.SessionExpired -= OnSessionExpired;
        AccountHub.Instance.BackgroundUnreadChanged -= OnBackgroundUnreadChanged;
        StopPollingLoop();
    }

    /// <summary>Every saved server, for the menu on the team's name.</summary>
    public System.Collections.ObjectModel.ObservableCollection<ServerEntry> Servers => AccountHub.Instance.Servers;

    /// <summary>The server menu is open.</summary>
    [ObservableProperty]
    public partial bool IsServerMenuOpen { get; set; }

    /// <summary>A mention or private message waits on another saved server: the team's name carries a green pastille.</summary>
    public bool OtherServersHaveMentions => AccountHub.Instance.BackgroundMentionCount > 0;

    /// <summary>Only other messages wait on another saved server: a plain dot instead.</summary>
    public bool OtherServersHaveUnread => !OtherServersHaveMentions && AccountHub.Instance.BackgroundHasUnread;

    /// <summary>Mentions and private messages waiting on the other saved servers, for the taskbar badge.</summary>
    public int OtherServersMentionCount => AccountHub.Instance.BackgroundMentionCount;

    private void OnBackgroundUnreadChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(OtherServersHaveMentions));
        OnPropertyChanged(nameof(OtherServersHaveUnread));
        OnPropertyChanged(nameof(OtherServersMentionCount));
        UnreadBadgeStateChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnTeamNameChanged(string value) => AccountHub.Instance.SetActiveTeamName(value);

    /// <summary>Another saved server was picked in the menu; the window's code-behind switches to it.</summary>
    public event EventHandler<ServerEntry>? SwitchServerRequested;

    /// <summary>"Ajouter un serveur…" was picked; the window's code-behind opens the sign-in screen.</summary>
    public event EventHandler? AddServerRequested;

    /// <summary>"Retirer ce serveur" was confirmed for the server on screen.</summary>
    public event EventHandler? RemoveServerRequested;

    [RelayCommand]
    private void ToggleServerMenu() => IsServerMenuOpen = !IsServerMenuOpen;

    [RelayCommand]
    private void SwitchServer(ServerEntry entry)
    {
        IsServerMenuOpen = false;
        if (!entry.IsActive || entry.NeedsSignIn)
        {
            SwitchServerRequested?.Invoke(this, entry);
        }
    }

    [RelayCommand]
    private void AddServer()
    {
        IsServerMenuOpen = false;
        AddServerRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The question before the server on screen is removed is shown.</summary>
    [ObservableProperty]
    public partial bool IsRemoveServerConfirmOpen { get; set; }

    public string RemoveServerQuestion => Loc.S.RemoveServerConfirm(TeamName.Length > 0 ? TeamName : _session.BaseUrl);

    [RelayCommand]
    private void RemoveServer()
    {
        IsServerMenuOpen = false;
        OnPropertyChanged(nameof(RemoveServerQuestion));
        IsRemoveServerConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelRemoveServer() => IsRemoveServerConfirmOpen = false;

    [RelayCommand]
    private void ConfirmRemoveServer()
    {
        IsRemoveServerConfirmOpen = false;
        RemoveServerRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Signs out of the server on screen and forgets it, for "Retirer ce
    /// serveur": everything it left running stops, and the server is told to
    /// drop the token. Its local data is deleted by whoever removes it from
    /// the saved servers.
    /// </summary>
    public async Task SignOutForRemovalAsync()
    {
        await EndSessionAsync();
        // Awaited, unlike a plain sign-out: the request goes through this
        // account in the core, and must be done before its data is deleted
        // (a request after that would open the account again). Not for
        // long, though: an unreachable server must not hold the removal up.
        try
        {
            await EndSessionOnServerAsync(_session.BaseUrl, _session.Token).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            CrashLogger.Write("logout", "the server did not answer in time; removing the server anyway");
        }
    }

    private int _sessionExpiryHandled;

    /// <summary>
    /// The server refused the session token. Raised on whichever thread made
    /// the failing call — several calls in flight can all fail at once — so
    /// only the first is acted on, and on the UI thread.
    /// </summary>
    private void OnSessionExpired(string? accountId)
    {
        // Another saved server's token: the background watcher's to handle.
        if (accountId != _session.AccountId)
        {
            return;
        }
        if (Interlocked.Exchange(ref _sessionExpiryHandled, 1) == 1)
        {
            return;
        }
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                CrashLogger.Write("session", "the server refused the session token; going back to the sign-in screen");
                await EndSessionAsync();
                SessionExpired?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                CrashLogger.Write("session: handling an expired session failed", ex);
            }
        });
    }

    [RelayCommand]
    private void OpenSearch() => IsSearchOpen = true;

    [RelayCommand]
    private void CloseSearch() => IsSearchOpen = false;

    /// <summary>
    /// Opens the browse panel and fetches the team's public channels.
    /// Network-only and re-fetched on every open: this is a discovery list,
    /// and offering a channel that has since been archived (or hiding one
    /// just created) is worse than a brief spinner.
    /// </summary>
    [RelayCommand]
    private async Task OpenBrowseChannelsAsync()
    {
        IsBrowseChannelsOpen = true;
        BrowseChannelsQuery = "";
        BrowseChannelsError = null;
        _browsableChannels = [];
        BrowseChannelResults.Clear();

        if (_teamId is null)
        {
            BrowseChannelsError = Loc.S.UnknownTeam;
            return;
        }

        IsBrowsingChannels = true;
        try
        {
            var channels = await _service.GetPublicChannelsAsync(_session.BaseUrl, _session.Token, _teamId);

            // The server lists every public channel, joined or not; only the
            // client knows which ones are already in the sidebar.
            var joinedIds = _loadedChannels.Select(c => c.Id).ToHashSet();
            _browsableChannels = channels
                .Where(c => !joinedIds.Contains(c.Id))
                .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => new BrowseChannelItem
                {
                    Id = c.Id,
                    DisplayName = c.DisplayName,
                    Name = c.Name,
                    Purpose = c.Purpose,
                })
                .ToList();
            ApplyBrowseChannelsFilter();
        }
        catch (MattermostServiceException ex)
        {
            BrowseChannelsError = ex.Message;
        }
        catch (Exception ex)
        {
            BrowseChannelsError = Loc.S.UnexpectedError(ex.Message);
        }
        finally
        {
            IsBrowsingChannels = false;
        }
    }

    [RelayCommand]
    private void CloseBrowseChannels() => IsBrowseChannelsOpen = false;

    /// <summary>Opens the "start a conversation" panel with the team already listed, so it's useful before a single keystroke.</summary>
    [RelayCommand]
    private async Task OpenNewConversationAsync()
    {
        IsNewConversationOpen = true;
        NewConversationError = null;
        PeopleResults.Clear();

        // Setting this fires SearchPeopleAsync via OnNewConversationQueryChanged —
        // but only if the value actually changes, so an already-empty query
        // (the usual case) needs the explicit call below.
        if (NewConversationQuery.Length == 0)
        {
            await SearchPeopleAsync();
        }
        else
        {
            NewConversationQuery = "";
        }
    }

    [RelayCommand]
    private void CloseNewConversation() => IsNewConversationOpen = false;

    private CancellationTokenSource? _peopleSearchCts;

    /// <summary>
    /// Searches the whole team, server-side, on every keystroke — unlike the
    /// channel browser, the directory is too big to hold locally and filter.
    /// A cancellation token guards against a slower earlier search landing
    /// after a newer one and replacing more current results.
    /// </summary>
    private async Task SearchPeopleAsync()
    {
        if (!IsNewConversationOpen || _teamId is not { } teamId)
        {
            return;
        }

        _peopleSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _peopleSearchCts = cts;

        IsSearchingPeople = true;
        NewConversationError = null;
        List<UserDto> results;
        try
        {
            results = await _service.SearchTeamUsersAsync(_session.BaseUrl, _session.Token, teamId, NewConversationQuery.Trim());
        }
        catch (MattermostServiceException ex)
        {
            if (!cts.IsCancellationRequested)
            {
                NewConversationError = ex.Message;
                IsSearchingPeople = false;
            }
            return;
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                NewConversationError = Loc.S.UnexpectedError(ex.Message);
                IsSearchingPeople = false;
            }
            return;
        }

        if (cts.IsCancellationRequested)
        {
            return;
        }

        PeopleResults.Clear();
        foreach (var user in results.Where(u => u.Id != _session.User.Id).Take(50))
        {
            PeopleResults.Add(new DirectoryUserItem
            {
                UserId = user.Id,
                DisplayName = user.DisplayName,
                Username = user.Username,
                Initials = user.Initials,
                AvatarHex = AvatarColorFor(user.Id),
            });
        }
        IsSearchingPeople = false;
        OnPropertyChanged(nameof(NoPeopleResults));
    }

    /// <summary>Closes the panel and hands off to the same open-or-create-DM path the avatar popover uses.</summary>
    [RelayCommand]
    private async Task StartConversationAsync(DirectoryUserItem item)
    {
        IsNewConversationOpen = false;
        await OpenDirectMessageWithAsync(item.UserId);
    }

    /// <summary>Filters the already-fetched list as the user types — no round trip, the whole list is in memory.</summary>
    private void ApplyBrowseChannelsFilter()
    {
        var query = BrowseChannelsQuery.Trim();
        BrowseChannelResults.Clear();
        foreach (var channel in _browsableChannels)
        {
            var matches = query.Length == 0
                || channel.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || channel.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase);
            if (matches)
            {
                BrowseChannelResults.Add(channel);
            }
        }
        OnPropertyChanged(nameof(NoBrowseChannelResults));
    }

    /// <summary>
    /// Joins a channel, then reloads the sidebar from the network and opens
    /// it. The full reload is deliberate: joining changes this user's
    /// membership list server-side, and re-running the normal load path is
    /// what keeps read state, favorites and ordering consistent rather than
    /// hand-patching a row into the list.
    /// </summary>
    [RelayCommand]
    private async Task JoinChannelAsync(BrowseChannelItem item)
    {
        if (item.IsJoining)
        {
            return;
        }

        item.IsJoining = true;
        try
        {
            await _service.JoinChannelAsync(_session.BaseUrl, _session.Token, item.Id, _session.User.Id);
            IsBrowseChannelsOpen = false;
            await RefreshFromNetworkAsync();
            await SelectChannelAsync(item.Id);
        }
        catch (MattermostServiceException ex)
        {
            BrowseChannelsError = ex.Message;
            IsBrowseChannelsOpen = true;
        }
        catch (Exception ex)
        {
            BrowseChannelsError = Loc.S.UnexpectedError(ex.Message);
            IsBrowseChannelsOpen = true;
        }
        finally
        {
            item.IsJoining = false;
        }
    }

    /// <summary>
    /// Bound to the search box's Enter key. Cache-first (instant, but only
    /// covers whatever's already been cached) then a real server-side
    /// search across the whole team's full history — same shape as every
    /// other cache-then-network read in this class.
    /// </summary>
    [RelayCommand]
    private async Task RunSearchAsync()
    {
        var query = SearchQuery.Trim();
        SearchResults.Clear();
        HasSearchResults = false;
        HasSearched = query.Length > 0;
        if (query.Length == 0)
        {
            return;
        }

        try
        {
            await PopulateSearchResultsAsync(await _service.SearchCachedMessagesAsync(query));
        }
        catch
        {
            // A cold cache / read glitch just means we wait for the network result below.
        }

        if (_teamId is null)
        {
            return;
        }

        try
        {
            var results = await _service.SearchMessagesAsync(_session.BaseUrl, _session.Token, _teamId, query);
            // The user may have already changed the search box while this was in flight.
            if (query == SearchQuery.Trim())
            {
                await PopulateSearchResultsAsync(results);
            }
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task PopulateSearchResultsAsync(List<PostDto> posts)
    {
        if (posts.Count == 0)
        {
            return;
        }

        var authorIds = posts.Select(p => p.UserId).Distinct();
        var authors = (await _service.GetCachedUsersAsync(authorIds)).ToDictionary(u => u.Id);
        var missing = authorIds.Where(id => !authors.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            try
            {
                foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, missing))
                {
                    authors[user.Id] = user;
                }
            }
            catch
            {
                // A missing author just shows as an unknown user below — not worth failing the whole search over.
            }
        }

        SearchResults.Clear();
        foreach (var post in posts.OrderByDescending(p => p.CreateAt))
        {
            var channel = _loadedChannels.FirstOrDefault(c => c.Id == post.ChannelId);
            authors.TryGetValue(post.UserId, out var author);
            SearchResults.Add(new SearchResultItem
            {
                PostId = post.Id,
                ChannelId = post.ChannelId,
                ChannelLabel = channel is null ? Loc.S.UnknownChannel : ChannelDisplayName(channel),
                AuthorName = author?.DisplayName ?? Loc.S.UnknownUser,
                AuthorInitials = author?.Initials ?? "?",
                AvatarHex = AvatarColorFor(post.UserId),
                TimeLabel = FormatSearchResultTime(post.CreateAt),
                Text = MessageTextParser.ToPlainText(post.Message),
            });
        }
        HasSearchResults = SearchResults.Count > 0;
    }

    /// <summary>Bound to a search result row — jumps to that exact message and closes the search panel.</summary>
    [RelayCommand]
    private async Task OpenSearchResultAsync(SearchResultItem result)
    {
        IsSearchOpen = false;
        await JumpToMessageAsync(result.ChannelId, result.PostId);
    }

    /// <summary>Bound to a reply's quoted-root preview — same jump/highlight behavior as a search result, just already knowing which channel and post.</summary>
    [RelayCommand]
    private Task JumpToQuotedMessage(MessageItem item)
    {
        if (item.ThreadRootId is not { } rootId || _activeChannelId is not { } channelId)
        {
            return Task.CompletedTask;
        }
        return JumpToMessageAsync(channelId, rootId);
    }

    /// <summary>
    /// Leaves the "looking at an older message" state, so the polling loop
    /// resumes painting new messages (and marking the channel read) for the
    /// active conversation. Safe to call when not in that state.
    /// </summary>
    private void ReturnToLiveConversation() => IsViewingJumpedMessage = false;

    /// <summary>How many jumps to a message have started — lets a channel load still in flight tell that one happened since, and leave the list alone.</summary>
    private int _jumpCount;

    /// <summary>Bound to the floating down-arrow: back to the newest message, and back to live updates with it.</summary>
    [RelayCommand]
    private void ReturnToLiveTail()
    {
        ReturnToLiveConversation();
        ScrollMessagesToEndRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Unlike SelectChannelAsync, this always re-fetches even if the target
    /// channel is already open — "already open" doesn't mean this specific
    /// message is currently painted, since the channel view normally only
    /// shows the most recent page.
    /// </summary>
    internal async Task JumpToMessageAsync(string channelId, string postId)
    {
        var channel = _loadedChannels.FirstOrDefault(c => c.Id == channelId);
        if (channel is null)
        {
            return;
        }

        _jumpCount++;

        var channelChanged = channelId != _activeChannelId;
        _activeChannelId = channelId;
        foreach (var item in Channels.Concat(FavoriteChannels))
        {
            item.IsSelected = item.Id == channelId;
        }
        foreach (var item in DirectMessages.Concat(FavoriteDirectMessages))
        {
            item.IsSelected = item.Id == channelId;
        }
        ShowActiveChannelName(channel);
        TypingIndicatorText = "";
        ErrorMessage = null;
        MarkChannelViewed(channelId);

        if (channelChanged)
        {
            // Arriving in another channel by a search result, a link or a
            // notification is a channel switch like any other: what belongs to
            // the channel and not to the message list has to follow. The
            // header's pin count and the pinned panel kept showing the channel
            // that had just been left, and the next launch reopened that one.
            Settings.RememberLastChannel(_session.AccountId, channelId);
            IsPinnedPanelOpen = false;
            PinnedMessages.Clear();
            PinnedCount = 0;
            _ = RefreshPinnedMessagesAsync(channelId);
            ClearBookmarks();
            ResetChannelFilesPanel();
            _ = RefreshBookmarksAsync(channelId);
        }

        try
        {
            // A message among the channel's recent ones — what clicking a
            // notification almost always lands on — is shown in the live
            // conversation, exactly as opening the channel would show it.
            // Painting a server window around it instead froze live updates
            // with the view already at the bottom, so nothing hinted that
            // new messages had stopped appearing.
            var cached = await _service.GetCachedPostsAsync(channelId);
            if (IsAmongRecentMessages(cached, postId))
            {
                var cachedAuthors = (await _service.GetCachedUsersAsync(cached.Select(p => p.UserId).Distinct()))
                    .ToDictionary(u => u.Id);
                if (channelId != _activeChannelId)
                {
                    return;
                }
                ReturnToLiveConversation();
                await PopulateMessagesWithOutboxAsync(channelId, cached, cachedAuthors);
            }
            else
            {
                var posts = await _service.GetPostsAroundMessageAsync(_session.BaseUrl, _session.Token, channelId, postId);
                var authorIds = posts.Select(p => p.UserId).Distinct();
                var authors = (await _service.GetUsersAsync(_session.BaseUrl, _session.Token, authorIds))
                    .ToDictionary(u => u.Id);

                if (channelId != _activeChannelId)
                {
                    return;
                }

                await PopulateMessagesWithOutboxAsync(channelId, posts, authors);
                IsViewingJumpedMessage = true;
            }

            var target = Messages.FirstOrDefault(m => m.Id == postId);
            if (target is not null)
            {
                ScrollToMessageRequested?.Invoke(this, target.Id);
                target.IsHighlighted = true;
                _ = ClearHighlightAfterDelayAsync(target);
            }
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>The server's default page when a channel is opened — the newest messages the cache is sure to hold without a hole.</summary>
    private const int RecentPageSize = 60;

    /// <summary>A silence longer than this between two cached messages is more likely a hole in the cache than a quiet channel.</summary>
    private static readonly TimeSpan MaxGapInRecentHistory = TimeSpan.FromDays(3);

    /// <summary>
    /// Whether a message sits in the channel's recent history as the cache
    /// holds it — unbroken from it down to the newest message — so showing
    /// the cached conversation shows it in its real surroundings.
    ///
    /// Being in the cache is not enough: a search result, a pinned message
    /// or a linked one is stored on its own, months or years older than the
    /// rest. Taken for recent, it was painted alone above the channel's
    /// latest messages, with nothing it was answering or answered by — the
    /// jump looked like it had gone nowhere. Measured on a real cache: most
    /// channels carried a few such strays, up to three years old.
    /// </summary>
    private static bool IsAmongRecentMessages(List<PostDto> cached, string postId)
    {
        var ordered = cached.OrderBy(p => p.CreateAt).ToList();
        var index = ordered.FindIndex(p => p.Id == postId);
        if (index < 0 || index < ordered.Count - RecentPageSize)
        {
            return false;
        }
        for (var i = index; i < ordered.Count - 1; i++)
        {
            if (ordered[i + 1].CreateAt - ordered[i].CreateAt > MaxGapInRecentHistory.TotalMilliseconds)
            {
                return false;
            }
        }
        return true;
    }

    private static async Task ClearHighlightAfterDelayAsync(MessageItem item)
    {
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        item.IsHighlighted = false;
    }

    [RelayCommand]
    private void DecreaseFontSize() =>
        Settings.MessageFontSize = AppSettings.ClampMessageFontSize(Settings.MessageFontSize - AppSettings.MessageFontSizeStep);

    [RelayCommand]
    private void IncreaseFontSize() =>
        Settings.MessageFontSize = AppSettings.ClampMessageFontSize(Settings.MessageFontSize + AppSettings.MessageFontSizeStep);

    [RelayCommand]
    private void ResetFontSize() => Settings.MessageFontSize = AppSettings.DefaultMessageFontSize;

    [RelayCommand]
    private void ToggleFormattingToolbar() => Settings.ShowFormattingToolbar = !Settings.ShowFormattingToolbar;

    [RelayCommand]
    private void ToggleThreadFormattingToolbar() => Settings.ShowThreadFormattingToolbar = !Settings.ShowThreadFormattingToolbar;

    /// <summary>
    /// A clicked link in a message. A link to another message on this same
    /// server jumps to it inside the app, like the official client does;
    /// anything else — or a message this user can't open here — goes to the
    /// default browser.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenLinkAsync(string url)
    {
        if (PostIdFromMessageLink(url) is { } postId && await TryJumpToLinkedMessageAsync(postId, channelId: null))
        {
            return;
        }
        OpenInBrowser(url);
    }

    /// <summary>Bound to the card under a message that links to another one.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenLinkedMessageAsync(LinkedMessageItem linked)
    {
        if (!await TryJumpToLinkedMessageAsync(linked.PostId, linked.ChannelId) && _teamUrlName is not null)
        {
            OpenInBrowser(MessageLink(linked.PostId));
        }
    }

    /// <summary>
    /// The chain button: puts this message's link on the clipboard, in the
    /// exact form Mattermost's own "Copy link" gives, so it works pasted in
    /// this app, in the official client, or in a browser alike.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CopyMessageLinkAsync(MessageItem item)
    {
        if (item.IsPending || _teamUrlName is null)
        {
            return;
        }
        CopyTextRequested?.Invoke(this, MessageLink(item.Id));
        item.IsLinkJustCopied = true;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        item.IsLinkJustCopied = false;
    }

    /// <summary>Raised to put text on the clipboard, which only the window can reach.</summary>
    public event EventHandler<string>? CopyTextRequested;

    private string MessageLink(string postId) => $"{_session.BaseUrl.TrimEnd('/')}/{_teamUrlName}/pl/{postId}";

    /// <summary>
    /// The message id in a link to a message on this server —
    /// "https://server/team/pl/&lt;id&gt;" — or null for any other link. A
    /// link to another server's message is left to the browser: this
    /// session couldn't open it anyway.
    /// </summary>
    private string? PostIdFromMessageLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link)
            || !Uri.TryCreate(_session.BaseUrl, UriKind.Absolute, out var server)
            || !string.Equals(link.Host, server.Host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var segments = link.AbsolutePath.Trim('/').Split('/');
        // Mattermost ids are always 26 letters and digits.
        return segments.Length >= 3 && segments[^2] == "pl" && segments[^1].Length == 26 && segments[^1].All(char.IsAsciiLetterOrDigit)
            ? segments[^1]
            : null;
    }

    /// <summary>
    /// Opens the linked message's channel on that message. False when it
    /// can't be done here: the message is gone, out of reach, or sits in a
    /// channel this user isn't a member of (the browser can still offer to
    /// join it). The channel is looked up only when the caller doesn't
    /// already know it — from the cache first, the server otherwise.
    /// </summary>
    private async Task<bool> TryJumpToLinkedMessageAsync(string postId, string? channelId)
    {
        if (channelId is null)
        {
            try
            {
                channelId = (await _service.GetPostAsync(_session.BaseUrl, _session.Token, postId)).ChannelId;
            }
            catch (MattermostServiceException)
            {
                return false;
            }
        }
        if (_loadedChannels.All(c => c.Id != channelId))
        {
            return false;
        }
        IsSearchOpen = false;
        IsPinnedPanelOpen = false;
        IsChannelFilesPanelOpen = false;
        await JumpToMessageAsync(channelId, postId);
        return true;
    }

    /// <summary>
    /// Opens a link in the user's default browser. Web and mail addresses only:
    /// the shell will open anything it is handed — a file, a program, a
    /// "search-ms:" or "ms-msdt:" address — and a link is text somebody else
    /// wrote, so the address has to be one that can only ever lead to a page.
    /// </summary>
    private static void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https" or "mailto"))
        {
            return;
        }

        try
        {
            // The address as parsed, not the text as written: the two can
            // differ — a quotation mark, say, which Uri escapes and the raw
            // text would hand to the browser's command line as it is.
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // A malformed or unsupported URL just doesn't open — no crash.
        }
    }

    /// <summary>
    /// What runs code when opened, or hands what it holds to something that
    /// does. An attachment is a file any member of the server chose to send:
    /// opening one of these from a click on a message would simply run it.
    /// The mark of the Web (<see cref="MarkOfTheWeb"/>) makes Windows ask
    /// first for some of them, not for all — a script for an interpreter the
    /// user installed, a OneNote notebook or a compiled help file run without
    /// a question — so these are never opened from the message.
    ///
    /// Beyond the classic programs and scripts, the second half is what
    /// phishing campaigns have actually used since: OneNote files carrying a
    /// script, compiled help, Excel add-ins (.xll), Remote Desktop files that
    /// hand the drives over (.rdp), ClickOnce shortcuts, troubleshooting
    /// packages (.diagcab), disk images that open as a folder of programs,
    /// Python scripts, and theme, search and shell-command files.
    ///
    /// The last lines add what opens an installer or a trust decision rather
    /// than a document: certificates (a click starts the wizard that installs
    /// one, and a root certificate installed on a stranger's say-so lets its
    /// owner read the user's HTTPS traffic), Office and Visual Studio add-ins,
    /// cabinet archives, saved web pages (.mht, a long-time phishing carrier),
    /// AutoHotkey and Perl scripts, old shell scraps, and the Linux packages
    /// and shell scripts a double-click can install or run.
    /// </summary>
    private static readonly HashSet<string> ProgramFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".msi", ".msp", ".msc", ".lnk", ".url", ".cpl", ".reg", ".jar", ".appx", ".msix", ".appinstaller",
        ".application", ".gadget", ".sct", ".settingcontent-ms", ".library-ms", ".search-ms",
        ".sh", ".command", ".desktop", ".app", ".appimage", ".run",
        ".one", ".onepkg", ".chm", ".hlp", ".xll", ".rdp", ".appref-ms", ".diagcab", ".diagpkg",
        ".iso", ".img", ".vhd", ".vhdx", ".py", ".pyw", ".pyz", ".pyzw", ".pyc",
        ".ws", ".wsc", ".scf", ".website", ".searchconnector-ms", ".theme", ".themepack", ".deskthemepack",
        ".msu", ".inf", ".ins", ".isp", ".jnlp", ".xbap", ".mde", ".accde", ".ade", ".adp",
        ".ps1xml", ".ps2", ".psc1", ".psd1", ".pssc", ".cdxml",
        ".cer", ".crt", ".der", ".p7b", ".p7c", ".spc", ".pfx", ".p12", ".sst", ".stl",
        ".vsto", ".xla", ".xlam", ".ppa", ".ppam", ".vsix", ".cab", ".mht", ".mhtml",
        ".ahk", ".pl", ".vb", ".shb", ".shs", ".msh", ".msh1", ".msh2", ".mshxml", ".msh1xml", ".msh2xml",
        ".deb", ".rpm", ".flatpakref", ".bash", ".zsh", ".csh", ".ksh",
    };

    /// <summary>
    /// Opens a downloaded attachment the way its type says — except a program,
    /// which is shown in the file manager instead, where opening it is a
    /// deliberate act rather than a click on a message.
    /// </summary>
    private static void OpenDownloadedFile(string path)
    {
        if (!ProgramFileExtensions.Contains(Path.GetExtension(path)))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"", UseShellExecute = true });
        }
        else if (Path.GetDirectoryName(path) is { } folder)
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
    }

    /// <summary>Bound to a click on a message attachment: downloads it (once — cached to disk after that), then opens it with the OS's own default handler for that file type.</summary>
    [RelayCommand]
    private Task OpenAttachmentAsync(AttachmentItem attachment) => OpenServerFileAsync(attachment);

    /// <summary>
    /// Opens a file from the server — an attachment, a bookmarked file, a row
    /// of the channel files panel: downloaded once (cached to disk after
    /// that), marked as coming from the Web, then opened by the OS's handler
    /// for its type, a program excepted (see OpenDownloadedFile).
    /// </summary>
    private async Task OpenServerFileAsync(IServerFile file)
    {
        if (file.IsDownloading)
        {
            return;
        }

        file.IsDownloading = true;
        try
        {
            var path = await _service.GetFilePathAsync(_session.BaseUrl, _session.Token, file.FileId, file.FileName);
            MarkOfTheWeb.Apply(path);
            OpenDownloadedFile(path);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch
        {
            // No app associated with this file type, or the OS declined to open it — not worth an app-wide error banner.
        }
        finally
        {
            file.IsDownloading = false;
        }
    }

    private bool _isPickingSavePath;

    /// <summary>Bound to an attachment's download button — see SaveServerFileAsync.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SaveAttachmentAsync(AttachmentItem attachment) => SaveServerFileAsync(attachment);

    /// <summary>
    /// Asks where to put a server file, then downloads it (once — cached to
    /// disk after that) and copies it there. Asked first, so the dialog opens
    /// at once however big the file is. Concurrent on purpose — one large
    /// file on its way mustn't grey out every other file's button — so the
    /// guards are its own.
    /// </summary>
    private async Task SaveServerFileAsync(IServerFile attachment)
    {
        if (attachment.IsDownloading || _isPickingSavePath || PickSavePathAsync is null)
        {
            return;
        }

        string? target;
        _isPickingSavePath = true;
        try
        {
            target = await PickSavePathAsync(attachment.FileName);
        }
        finally
        {
            _isPickingSavePath = false;
        }
        if (target is null || attachment.IsDownloading)
        {
            return;
        }

        attachment.IsDownloading = true;
        try
        {
            var cached = await _service.GetFilePathAsync(_session.BaseUrl, _session.Token, attachment.FileId, attachment.FileName);
            await Task.Run(() =>
            {
                // The contents alone, then a mark of its own: a saved copy is
                // the one the user double-clicks later, in Explorer, and File.Copy
                // would leave whether it is marked up to what the cached copy
                // happens to carry.
                using (var from = File.OpenRead(cached))
                using (var to = File.Create(target))
                {
                    from.CopyTo(to);
                }
                MarkOfTheWeb.Apply(target);
            });
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = Loc.S.SaveAttachmentFailed(ex.Message);
            return;
        }
        finally
        {
            attachment.IsDownloading = false;
        }

        attachment.IsJustSaved = true;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        attachment.IsJustSaved = false;
    }

    /// <summary>Toggles the current user's own reaction on a message — clicking a reaction pill you already reacted with removes it.</summary>
    [RelayCommand]
    private async Task ToggleReactionAsync(ReactionItem reaction)
    {
        try
        {
            var updated = reaction.ReactedByMe
                ? await _service.RemoveReactionAsync(_session.BaseUrl, _session.Token, _session.User.Id, reaction.PostId, reaction.EmojiName)
                : await _service.AddReactionAsync(_session.BaseUrl, _session.Token, _session.User.Id, reaction.PostId, reaction.EmojiName);
            ApplyUpdatedReactions(reaction.PostId, updated);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// One click on a message's hover bar: reacts with that emoji, or takes
    /// the reaction back if it's already yours — the same toggle as clicking
    /// the pill, so the shortcut and the pill never disagree.
    /// </summary>
    public async Task QuickReactAsync(MessageItem message, EmojiPickerItem emoji)
    {
        var mine = message.Reactions.FirstOrDefault(r => r.EmojiName == emoji.Name && r.ReactedByMe);
        try
        {
            var updated = mine is not null
                ? await _service.RemoveReactionAsync(_session.BaseUrl, _session.Token, _session.User.Id, message.Id, emoji.Name)
                : await _service.AddReactionAsync(_session.BaseUrl, _session.Token, _session.User.Id, message.Id, emoji.Name);
            if (mine is null)
            {
                RecordEmojiUse(emoji.Name);
            }
            ApplyUpdatedReactions(message.Id, updated);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// Fills a reaction pill's tooltip with who reacted, the first time the
    /// pointer rests on it. Names come from the local cache, and only the
    /// people it doesn't know yet are asked of the server — if that fails
    /// (offline), they show as unknown and the next hover tries again.
    /// </summary>
    public async Task ResolveReactorNamesAsync(ReactionItem reaction)
    {
        if (reaction.ReactorsRequested)
        {
            return;
        }
        reaction.ReactorsRequested = true;

        var myId = _session.User.Id;
        var others = reaction.UserIds.Where(id => id != myId).ToList();
        var users = new Dictionary<string, UserDto>();
        try
        {
            if (others.Count > 0)
            {
                users = (await _service.GetCachedUsersAsync(others)).ToDictionary(u => u.Id);
                var missing = others.Where(id => !users.ContainsKey(id)).ToList();
                if (missing.Count > 0)
                {
                    foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, missing))
                    {
                        users[user.Id] = user;
                    }
                }
            }
        }
        catch
        {
            reaction.ReactorsRequested = false;
        }

        var names = new List<string>();
        if (reaction.ReactedByMe)
        {
            names.Add(Loc.S.You);
        }
        names.AddRange(others.Select(id => users.TryGetValue(id, out var u) ? u.DisplayName : Loc.S.UnknownUser));
        reaction.ReactorsText = FormatReactorsText(names, reaction.ReactedByMe, reaction.EmojiName);
    }

    /// <summary>"Vous et Alice avez réagi avec :+1:", "Alice, Bob et 3 autres ont réagi avec :tada:" — capped so a hugely popular reaction doesn't get a wall of names.</summary>
    private static string FormatReactorsText(List<string> names, bool includesMe, string emojiName)
    {
        const int maxShown = 10;
        var shown = names.Take(maxShown).ToList();
        var hidden = names.Count - shown.Count;
        if (hidden > 0)
        {
            shown.Add(Loc.S.OtherPeople(hidden));
        }

        var list = shown.Count == 1
            ? shown[0]
            : Loc.S.JoinLastName(string.Join(", ", shown.Take(shown.Count - 1)), shown[^1]);
        return Loc.S.ReactedWith(list, includesMe, names.Count, emojiName);
    }

    /// <summary>
    /// Pins or unpins a message. The conversation and the panel are both
    /// updated from the post the server hands back rather than from what we
    /// assumed — if the pin were refused (no permission, message deleted
    /// under us), showing it as pinned anyway would be a lie the next poll
    /// would silently undo.
    /// </summary>
    [RelayCommand]
    private async Task TogglePinAsync(MessageItem? message)
    {
        if (message is null || message.IsPending)
        {
            return;
        }

        var wanted = !message.IsPinned;
        try
        {
            var updated = await _service.SetPostPinnedAsync(_session.BaseUrl, _session.Token, message.Id, wanted);
            ApplyPinnedState(updated.Id, updated.IsPinned);
            await RefreshPinnedMessagesAsync(_activeChannelId);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>Moves one message's pin marker wherever that message is currently on screen — the conversation, a thread reply, or the thread's root.</summary>
    private void ApplyPinnedState(string postId, bool isPinned)
    {
        // A pinned message gets its header back when it was grouped, so this
        // can change its height like a reaction does.
        MessageRowsChanging?.Invoke(this, EventArgs.Empty);
        foreach (var message in Messages)
        {
            if (message.Id == postId)
            {
                message.IsPinned = isPinned;
            }
        }
        foreach (var reply in ThreadReplies)
        {
            if (reply.Id == postId)
            {
                reply.IsPinned = isPinned;
            }
        }
        if (ThreadRootMessage is { } root && root.Id == postId)
        {
            root.IsPinned = isPinned;
        }
    }

    [RelayCommand]
    private async Task OpenPinnedPanelAsync()
    {
        IsPinnedPanelOpen = true;
        IsChannelFilesPanelOpen = false;
        await RefreshPinnedMessagesAsync(_activeChannelId);
    }

    [RelayCommand]
    private void ClosePinnedPanel() => IsPinnedPanelOpen = false;

    private void ResetMembersPanel()
    {
        IsMembersPanelOpen = false;
        _membersChannelId = null;
        _channelMembers = [];
        ChannelMemberResults = [];
        ChannelMemberCount = 0;
        MembersQuery = "";
        MembersError = null;
        IsLoadingMembers = false;
        OnPropertyChanged(nameof(NoMemberResults));
    }

    [RelayCommand]
    private void CloseMembersPanel() => IsMembersPanelOpen = false;

    /// <summary>Opens the member list: the cached one paints at once, then the server's replaces it.</summary>
    [RelayCommand]
    private async Task OpenMembersPanelAsync()
    {
        if (_activeChannelId is not { } channelId)
        {
            return;
        }

        IsMembersPanelOpen = true;
        IsPinnedPanelOpen = false;
        IsChannelFilesPanelOpen = false;
        MembersError = null;
        MembersQuery = "";
        if (_membersChannelId != channelId)
        {
            _channelMembers = [];
            ChannelMemberResults = [];
            ChannelMemberCount = 0;
        }
        _membersChannelId = channelId;
        IsLoadingMembers = _channelMembers.Count == 0;

        try
        {
            try
            {
                await PopulateMembersAsync(channelId, await _service.GetCachedChannelMembersAsync(channelId));
            }
            catch (MattermostServiceException ex)
            {
                CrashLogger.Write("members: cached read failed", ex);
            }

            try
            {
                await PopulateMembersAsync(
                    channelId,
                    await _service.GetChannelMembersAsync(_session.BaseUrl, _session.Token, channelId));
            }
            catch (MattermostServiceException ex)
            {
                if (channelId == _activeChannelId)
                {
                    // A cached list that is already on screen stays; the error only shows when there is nothing else.
                    if (_channelMembers.Count == 0)
                    {
                        MembersError = ex.Message;
                    }
                }
            }
            catch (Exception ex)
            {
                if (channelId == _activeChannelId && _channelMembers.Count == 0)
                {
                    MembersError = Loc.S.UnexpectedError(ex.Message);
                }
            }
        }
        finally
        {
            if (channelId == _activeChannelId)
            {
                IsLoadingMembers = false;
            }
        }
    }

    private async Task PopulateMembersAsync(string channelId, List<string> userIds)
    {
        if (userIds.Count == 0 || channelId != _activeChannelId)
        {
            return;
        }

        var users = (await _service.GetCachedUsersAsync(userIds)).ToDictionary(u => u.Id);
        var missing = userIds.Where(id => !users.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            try
            {
                foreach (var chunk in missing.Chunk(200))
                {
                    foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, chunk))
                    {
                        users[user.Id] = user;
                    }
                }
            }
            catch (MattermostServiceException ex)
            {
                // Offline: the people the cache knows are still worth showing.
                CrashLogger.Write("members: user lookup failed", ex);
            }
        }

        // Presence is never cached, so ask for it every time; it is cosmetic and a failure just leaves everyone grey.
        // A few batches at a time rather than one after another: a channel of
        // thousands is dozens of batches, each a full round trip.
        try
        {
            using var slots = new SemaphoreSlim(4);
            var batches = await Task.WhenAll(userIds.Chunk(200).Select(async chunk =>
            {
                await slots.WaitAsync();
                try
                {
                    return await _service.GetStatusesAsync(_session.BaseUrl, _session.Token, chunk);
                }
                finally
                {
                    slots.Release();
                }
            }));
            foreach (var status in batches.SelectMany(batch => batch))
            {
                _presenceByUserId[status.UserId] = ToPresence(status.Status);
            }
        }
        catch (MattermostServiceException ex)
        {
            CrashLogger.Write("members: presence read failed", ex);
        }

        if (channelId != _activeChannelId)
        {
            return;
        }

        _channelMembers = userIds
            .Where(users.ContainsKey)
            .Select(id => users[id])
            .Select(user => new ChannelMemberItem
            {
                UserId = user.Id,
                DisplayName = user.DisplayName,
                Username = user.Username,
                Initials = user.Initials,
                AvatarHex = AvatarColorFor(user.Id),
                Presence = _presenceByUserId.TryGetValue(user.Id, out var presence) ? presence : PresenceStatus.Offline,
                CanMessage = user.Id != _session.User.Id,
            })
            .OrderBy(m => m.Presence == PresenceStatus.Offline ? 1 : 0)
            .ThenBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        ChannelMemberCount = userIds.Count;
        IsLoadingMembers = false;
        ApplyMembersFilter();
    }

    private void ApplyMembersFilter()
    {
        var query = MembersQuery.Trim();
        ChannelMemberResults = query.Length == 0
            ? _channelMembers
            : _channelMembers
                .Where(member => member.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || member.Username.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .ToList();
    }

    /// <summary>Clicking a member opens the conversation with them, as in the official client.</summary>
    [RelayCommand]
    private async Task OpenMemberConversationAsync(ChannelMemberItem? item)
    {
        if (item is not { CanMessage: true })
        {
            return;
        }
        IsMembersPanelOpen = false;
        await OpenDirectMessageWithAsync(item.UserId);
    }

    /// <summary>Bound to a row in the pinned panel — closes it and jumps the conversation to that message.</summary>
    [RelayCommand]
    private async Task JumpToPinnedMessageAsync(PinnedMessageItem? item)
    {
        if (item is null)
        {
            return;
        }
        IsPinnedPanelOpen = false;
        if (_activeChannelId is { } channelId)
        {
            await JumpToMessageAsync(channelId, item.PostId);
        }
    }

    [RelayCommand]
    private async Task UnpinFromPanelAsync(PinnedMessageItem? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            var updated = await _service.SetPostPinnedAsync(_session.BaseUrl, _session.Token, item.PostId, false);
            ApplyPinnedState(updated.Id, updated.IsPinned);
            await RefreshPinnedMessagesAsync(_activeChannelId);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// Cache first, then the network — the same shape as everything else
    /// here, so the panel and the header count paint instantly on a channel
    /// already visited and correct themselves a moment later.
    ///
    /// The network pass also reconciles: the server's pinned list says what
    /// IS pinned, so the core clears the channel's flags before laying the
    /// answer down, and a message unpinned by someone else disappears from
    /// here by being absent rather than by being reported.
    /// </summary>
    private async Task RefreshPinnedMessagesAsync(string? channelId)
    {
        if (string.IsNullOrEmpty(channelId))
        {
            return;
        }

        try
        {
            await PopulatePinnedAsync(channelId, await _service.GetCachedPinnedPostsAsync(channelId));
        }
        catch (MattermostServiceException ex)
        {
            CrashLogger.Write("pinned: cached read failed", ex);
        }

        try
        {
            await PopulatePinnedAsync(
                channelId,
                await _service.GetPinnedPostsAsync(_session.BaseUrl, _session.Token, channelId));
        }
        catch (MattermostServiceException ex)
        {
            // Offline, or the server refused — whatever the cache had stays up.
            CrashLogger.Write("pinned: network read failed", ex);
        }
    }

    private async Task PopulatePinnedAsync(string channelId, List<PostDto> posts)
    {
        // The user may have clicked away while this was in flight; painting
        // another channel's pins over the current one would be worse than
        // painting nothing.
        if (channelId != _activeChannelId)
        {
            return;
        }

        var authors = (await _service.GetCachedUsersAsync(posts.Select(p => p.UserId).Distinct()))
            .ToDictionary(u => u.Id);

        PinnedMessages.Clear();
        foreach (var post in posts)
        {
            authors.TryGetValue(post.UserId, out var author);
            PinnedMessages.Add(new PinnedMessageItem
            {
                PostId = post.Id,
                AuthorName = author?.DisplayName ?? Loc.S.UnknownUser,
                AuthorInitials = author?.Initials ?? "?",
                AvatarHex = AvatarColorFor(post.UserId),
                TimeLabel = FormatTime(post.CreateAt),
                Text = MessageTextParser.ToPlainText(post.Message),
            });
        }
        PinnedCount = PinnedMessages.Count;
    }

    /// <summary>The channel files panel, opened from the header's file icon.</summary>
    [ObservableProperty]
    public partial bool IsChannelFilesPanelOpen { get; set; }

    public ObservableCollection<ChannelFileItem> ChannelFiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoChannelFiles))]
    public partial bool HasChannelFiles { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoChannelFiles))]
    public partial bool IsLoadingChannelFiles { get; set; }

    [ObservableProperty]
    public partial bool CanLoadMoreChannelFiles { get; set; }

    /// <summary>The server couldn't be reached: the list is only what the cached messages carry.</summary>
    [ObservableProperty]
    public partial bool IsChannelFilesOffline { get; set; }

    public bool ShowNoChannelFiles => !HasChannelFiles && !IsLoadingChannelFiles;

    private string? _channelFilesChannelId;
    private int _channelFilesNextPage;

    private void ResetChannelFilesPanel()
    {
        IsChannelFilesPanelOpen = false;
        _channelFilesChannelId = null;
        ChannelFiles.Clear();
        HasChannelFiles = false;
        CanLoadMoreChannelFiles = false;
        IsChannelFilesOffline = false;
        IsLoadingChannelFiles = false;
    }

    /// <summary>
    /// Opens the files panel: the files of the cached messages paint at once,
    /// then the server's list — which also has the files of messages never
    /// loaded here — replaces them. Fetched afresh at each opening: a list
    /// of files is cheap, and a stale one would hide what was just posted.
    /// </summary>
    [RelayCommand]
    private async Task OpenChannelFilesPanelAsync()
    {
        if (_activeChannelId is not { } channelId || _teamId is not { } teamId)
        {
            return;
        }

        IsChannelFilesPanelOpen = true;
        IsPinnedPanelOpen = false;
        IsMembersPanelOpen = false;
        _channelFilesChannelId = channelId;
        IsChannelFilesOffline = false;
        CanLoadMoreChannelFiles = false;
        IsLoadingChannelFiles = true;
        try
        {
            try
            {
                await PopulateChannelFilesAsync(channelId, await _service.GetCachedChannelFilesAsync(channelId), append: false);
            }
            catch (MattermostServiceException ex)
            {
                CrashLogger.Write("channel files: cached read failed", ex);
            }

            try
            {
                var (files, hasMore) = await _service.SearchChannelFilesAsync(_session.BaseUrl, _session.Token, teamId, channelId, 0);
                if (await PopulateChannelFilesAsync(channelId, files, append: false))
                {
                    _channelFilesNextPage = 1;
                    CanLoadMoreChannelFiles = hasMore;
                }
            }
            catch (MattermostServiceException ex)
            {
                // Offline, or the server refused: the cached list stays, and says what it is.
                CrashLogger.Write("channel files: network read failed", ex);
                if (_channelFilesChannelId == channelId)
                {
                    IsChannelFilesOffline = true;
                }
            }
        }
        finally
        {
            if (_channelFilesChannelId == channelId)
            {
                IsLoadingChannelFiles = false;
            }
        }
    }

    [RelayCommand]
    private async Task LoadMoreChannelFilesAsync()
    {
        if (_channelFilesChannelId is not { } channelId || _teamId is not { } teamId || IsLoadingChannelFiles)
        {
            return;
        }

        IsLoadingChannelFiles = true;
        try
        {
            var (files, hasMore) = await _service.SearchChannelFilesAsync(
                _session.BaseUrl, _session.Token, teamId, channelId, _channelFilesNextPage);
            if (await PopulateChannelFilesAsync(channelId, files, append: true))
            {
                _channelFilesNextPage++;
                CanLoadMoreChannelFiles = hasMore;
            }
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            if (_channelFilesChannelId == channelId)
            {
                IsLoadingChannelFiles = false;
            }
        }
    }

    [RelayCommand]
    private void CloseChannelFilesPanel() => IsChannelFilesPanelOpen = false;

    /// <summary>Returns false when the panel moved to another channel (or closed) meanwhile, and nothing was painted.</summary>
    private async Task<bool> PopulateChannelFilesAsync(string channelId, List<ChannelFileDto> files, bool append)
    {
        if (_channelFilesChannelId != channelId)
        {
            return false;
        }

        // Uploaders this cache hasn't met (a file from long before this app
        // was installed, say) are asked for once; a name is worth a request.
        var authorIds = files.Select(f => f.UserId).Where(id => id.Length > 0).Distinct().ToList();
        var authors = (await _service.GetCachedUsersAsync(authorIds)).ToDictionary(u => u.Id);
        var missing = authorIds.Where(id => !authors.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            try
            {
                foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, missing))
                {
                    authors[user.Id] = user;
                }
            }
            catch (MattermostServiceException)
            {
                // Offline: those rows say "unknown" rather than wait.
            }
        }
        if (_channelFilesChannelId != channelId)
        {
            return false;
        }

        if (!append)
        {
            ChannelFiles.Clear();
        }
        var shown = ChannelFiles.Select(f => f.FileId).ToHashSet();
        foreach (var file in files)
        {
            if (!shown.Add(file.Id))
            {
                continue;
            }
            authors.TryGetValue(file.UserId, out var author);
            var when = $"{FormatDateSeparator(LocalDayOf(file.CreateAt))} {FormatTime(file.CreateAt)}";
            var extension = file.Extension.Trim().TrimStart('.');
            ChannelFiles.Add(new ChannelFileItem
            {
                FileId = file.Id,
                PostId = file.PostId,
                FileName = AttachmentItem.WithoutDirectionControls(file.Name),
                // A badge, not a sentence: long or odd "extensions" are left out.
                TypeLabel = extension.Length is > 0 and <= 4 && extension.All(char.IsAsciiLetterOrDigit)
                    ? extension.ToUpperInvariant()
                    : "",
                Details = $"{author?.DisplayName ?? Loc.S.UnknownUser} · {when} · {AttachmentItem.FormatSize(file.Size)}",
            });
        }
        HasChannelFiles = ChannelFiles.Count > 0;
        return true;
    }

    /// <summary>Bound to a row of the files panel: opens the file like an attachment.</summary>
    [RelayCommand]
    private Task OpenChannelFileAsync(ChannelFileItem? item) => item is null ? Task.CompletedTask : OpenServerFileAsync(item);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SaveChannelFileAsync(ChannelFileItem? item) => item is null ? Task.CompletedTask : SaveServerFileAsync(item);

    /// <summary>Bound to a row's "go to message" button — closes the panel and jumps to the message the file came with.</summary>
    [RelayCommand]
    private async Task JumpToChannelFileMessageAsync(ChannelFileItem? item)
    {
        if (item is null || item.PostId.Length == 0 || _activeChannelId is not { } channelId)
        {
            return;
        }
        IsChannelFilesPanelOpen = false;
        await JumpToMessageAsync(channelId, item.PostId);
    }

    private void ClearBookmarks()
    {
        Bookmarks.Clear();
        HasBookmarks = false;
        _lastBookmarksStamp = null;
    }

    /// <summary>
    /// The bookmark bar, cache first then the server — the same shape as the
    /// pinned messages. The network pass replaces the cached list in the
    /// core; a change made later by someone else arrives through the
    /// WebSocket and the poll's bookmark stamp (see PollOpenChannelAsync).
    /// </summary>
    private async Task RefreshBookmarksAsync(string? channelId)
    {
        if (string.IsNullOrEmpty(channelId))
        {
            return;
        }

        try
        {
            PopulateBookmarks(channelId, await _service.GetCachedChannelBookmarksAsync(channelId));
        }
        catch (Exception ex)
        {
            CrashLogger.Write("bookmarks: cached read failed", ex);
        }

        try
        {
            PopulateBookmarks(
                channelId,
                await _service.GetChannelBookmarksAsync(_session.BaseUrl, _session.Token, channelId));
        }
        catch (Exception ex)
        {
            // Offline, or the server refused — whatever the cache had stays up.
            CrashLogger.Write("bookmarks: network read failed", ex);
        }
    }

    private void PopulateBookmarks(string channelId, List<ChannelBookmarkDto> bookmarks)
    {
        // Clicked away meanwhile: another channel's bar would be wrong.
        if (channelId != _activeChannelId)
        {
            return;
        }

        Bookmarks.Clear();
        foreach (var bookmark in bookmarks)
        {
            var isFile = bookmark.Type == "file";
            if (isFile && bookmark.File is null)
            {
                // A file bookmark whose file the server didn't send: nothing to open.
                continue;
            }

            var fileName = isFile ? AttachmentItem.WithoutDirectionControls(bookmark.File!.Name) : "";
            var label = AttachmentItem.WithoutDirectionControls(bookmark.DisplayName);
            if (label.Length == 0)
            {
                label = isFile ? fileName : bookmark.LinkUrl;
            }

            Bookmarks.Add(new BookmarkItem
            {
                Id = bookmark.Id,
                Label = label,
                IsFile = isFile,
                Url = isFile ? "" : bookmark.LinkUrl,
                FileId = isFile ? bookmark.File!.Id : "",
                FileName = fileName,
                // Standard emoji only; a server custom one would need its
                // picture fetched, and the plain icon says enough.
                Glyph = bookmark.Emoji.Length > 0 && EmojiShortcodes.IsKnown(bookmark.Emoji)
                    ? EmojiShortcodes.ToGlyph(bookmark.Emoji)
                    : "",
                Tip = isFile
                    ? $"{fileName} · {AttachmentItem.FormatSize(bookmark.File!.Size)}"
                    : bookmark.LinkUrl,
            });
        }
        HasBookmarks = Bookmarks.Count > 0;
    }

    /// <summary>
    /// Bound to a bookmark in the bar. A link goes where a link in a message
    /// would (a message on this server opens in the app, anything else in the
    /// browser, web and mail addresses only); a file is downloaded and opened
    /// exactly like an attachment, programs included in what is only shown
    /// in the file manager rather than run.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenBookmarkAsync(BookmarkItem? bookmark)
    {
        if (bookmark is null)
        {
            return;
        }
        if (!bookmark.IsFile)
        {
            await OpenLinkAsync(bookmark.Url);
            return;
        }
        await OpenServerFileAsync(bookmark);
    }

    /// <summary>Bound to a message's "+" button — opens the emoji picker targeting that specific message.</summary>
    [RelayCommand]
    private async Task OpenEmojiPickerAsync(string postId)
    {
        _emojiPickerTargetPostId = postId;
        OpenEmojiPickerFor(EmojiPickerTarget.Reaction);
        await EnsureCustomEmojiLoadedAsync();
    }

    /// <summary>Bound to the channel composer's smiley — same picker, but a pick types the emoji instead of reacting with it.</summary>
    [RelayCommand]
    private async Task OpenComposerEmojiPickerAsync()
    {
        OpenEmojiPickerFor(EmojiPickerTarget.Composer);
        await EnsureCustomEmojiLoadedAsync();
    }

    [RelayCommand]
    private async Task OpenThreadEmojiPickerAsync()
    {
        OpenEmojiPickerFor(EmojiPickerTarget.ThreadComposer);
        await EnsureCustomEmojiLoadedAsync();
    }

    /// <summary>
    /// Whether the picker has been opened this session. The list of custom
    /// emoji is loaded early (reactions and message text need the name-to-id
    /// table), but the picture for each one is only needed to draw its
    /// swatch — so the pictures wait for the first time the picker opens.
    /// Loading them up front decoded all of the server's custom emoji at
    /// startup, 199 of them on this server, for a picker most sessions never
    /// open. Emoji used in reactions and messages still load on their own.
    /// </summary>
    private bool _emojiSwatchesWanted;

    private void OpenEmojiPickerFor(EmojiPickerTarget target)
    {
        if (!_emojiSwatchesWanted)
        {
            _emojiSwatchesWanted = true;
            foreach (var item in _allCustomEmoji)
            {
                _ = LoadCustomEmojiImageAsync(item);
            }
        }

        _emojiPickerTarget = target;
        EmojiPickerReturnsToThread = target == EmojiPickerTarget.ThreadComposer;
        OnPropertyChanged(nameof(EmojiPickerTitle));

        // Assigning "" raises nothing when the box is already empty, so the
        // refresh is called outright rather than left to the change handler.
        EmojiSearchText = "";
        RefreshEmojiResults();
        RefreshFrequentEmoji();

        IsEmojiPickerOpen = true;
        EmojiSearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CloseEmojiPicker() => IsEmojiPickerOpen = false;

    /// <summary>
    /// Bound to a swatch in the emoji picker: adds the reaction, or types the
    /// emoji into a composer, depending on which button opened the picker.
    /// Either way the pick is counted, so the "most used" row reflects how
    /// this person actually writes rather than only how they react.
    /// </summary>
    [RelayCommand]
    private async Task PickEmojiAsync(string emojiName)
    {
        var target = _emojiPickerTarget;
        var postId = _emojiPickerTargetPostId;
        IsEmojiPickerOpen = false;
        RecordEmojiUse(emojiName);

        if (target != EmojiPickerTarget.Reaction)
        {
            EmojiInsertRequested?.Invoke(
                this, (EmojiInsertText(emojiName), target == EmojiPickerTarget.ThreadComposer));
            return;
        }

        if (postId is null)
        {
            return;
        }

        try
        {
            var updated = await _service.AddReactionAsync(_session.BaseUrl, _session.Token, _session.User.Id, postId, emojiName);
            ApplyUpdatedReactions(postId, updated);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// What a picked emoji actually types. A standard emoji goes in as the
    /// character itself rather than as ":tada:" — both render here, but the
    /// character also survives anywhere that doesn't expand shortcodes, and
    /// it's what Windows' own emoji panel produces, so the two ways of
    /// inserting one agree. A custom emoji has no character to type, so it
    /// goes in as its shortcode, which is the only form the server knows.
    /// </summary>
    private static string EmojiInsertText(string emojiName) =>
        EmojiShortcodes.IsKnown(emojiName) ? EmojiShortcodes.ToGlyph(emojiName) : $":{emojiName}:";

    /// <summary>
    /// Enter in the search box takes the obvious match. It does nothing
    /// while no search is running: the first entry in the full grid is
    /// arbitrary, and picking it would be a surprise rather than a shortcut.
    /// </summary>
    [RelayCommand]
    private async Task PickFirstEmojiResultAsync()
    {
        if (!IsEmojiSearchActive)
        {
            return;
        }

        var first = StandardEmojiOptions.FirstOrDefault() ?? CustomEmojiOptions.FirstOrDefault();
        if (first is not null)
        {
            await PickEmojiAsync(first.Name);
        }
    }

    /// <summary>Bound to a swatch in the tone strip. The choice is a persisted preference, so it's applied to every entry in place rather than only to this pick.</summary>
    [RelayCommand]
    private void PickSkinTone(EmojiSkinTone tone)
    {
        Settings.SkinTone = tone;
        ApplySkinTone();
    }

    /// <summary>How many entries the "most used" row holds — two rows of five in the picker's width.</summary>
    private const int FrequentEmojiCount = 10;

    /// <summary>How many of those the message hover bar shows directly.</summary>
    private const int HoverEmojiCount = 5;

    /// <summary>How many matches one emoji grid will draw for a search — see the note in Narrow.</summary>
    private const int MaxEmojiResults = 250;

    /// <summary>
    /// What the "most used" row falls back to before anyone has picked
    /// anything, and what tops it up while the tally is still short. An empty
    /// row on day one would just look broken, and these are the ones people
    /// reach for first anyway.
    /// </summary>
    private static readonly string[] DefaultFrequentEmoji =
        ["+1", "smile", "joy", "heart", "tada", "rocket", "eyes", "pray", "clap", "fire"];

    private static readonly EmojiSkinTone[] SkinTones =
    [
        EmojiSkinTone.Default,
        EmojiSkinTone.Light,
        EmojiSkinTone.MediumLight,
        EmojiSkinTone.Medium,
        EmojiSkinTone.MediumDark,
        EmojiSkinTone.Dark,
    ];

    /// <summary>
    /// Builds the standard emoji set and the tone strip once, at startup,
    /// rather than on first open: the picker is opened mid-conversation and
    /// should appear instantly, and this is a few hundred small objects.
    /// </summary>
    private void InitializeEmojiPicker()
    {
        foreach (var (shortcode, glyph, common) in EmojiShortcodes.PickerEntries)
        {
            _allStandardEmoji.Add(EmojiPickerItem.Standard(shortcode, glyph, common, Settings.SkinTone));
        }

        foreach (var tone in SkinTones)
        {
            SkinToneOptions.Add(new SkinToneOption
            {
                Tone = tone,
                Swatch = EmojiShortcodes.ToneSwatch(tone),
            });
        }

        ApplySkinTone();
        RefreshEmojiResults();
        RefreshFrequentEmoji();
    }

    /// <summary>Re-skins every entry that takes a tone, in place, and moves the selection ring in the tone strip.</summary>
    private void ApplySkinTone()
    {
        foreach (var option in SkinToneOptions)
        {
            option.IsSelected = option.Tone == Settings.SkinTone;
        }

        foreach (var item in _allStandardEmoji)
        {
            item.ApplyTone(Settings.SkinTone);
        }
    }

    /// <summary>Narrows both grids to the search box's contents — everything, when it's empty.</summary>
    private void RefreshEmojiResults()
    {
        var query = EmojiPickerItem.NormalizeQuery(EmojiSearchText);
        Narrow(StandardEmojiOptions, _allStandardEmoji, query);
        Narrow(CustomEmojiOptions, _allCustomEmoji, query);

        OnPropertyChanged(nameof(IsEmojiSearchActive));
        OnPropertyChanged(nameof(ShowFrequentEmoji));
        OnPropertyChanged(nameof(HasStandardEmojiResults));
        OnPropertyChanged(nameof(HasCustomEmojiResults));
        OnPropertyChanged(nameof(HasNoEmojiResults));

        /// <summary>
        /// Reconciles in place instead of Clear-then-refill. The unfiltered
        /// standard set is several hundred swatches, and a Clear tears down
        /// and rebuilds every one of them — on each keystroke, and again on
        /// each backspace. What's shown is always a subsequence of the
        /// master list in the same order, which is what lets a single walk
        /// do it: anything found out of place has simply dropped out.
        /// </summary>
        static void Narrow(ObservableCollection<EmojiPickerItem> shown, List<EmojiPickerItem> all, string query)
        {
            var index = 0;
            foreach (var item in all)
            {
                // A one-letter query matches most of the standard set, and
                // every match drawn is a real button built on the spot. Past
                // a couple of screenfuls nobody is reading them anyway, so
                // the rest wait for a more specific query.
                if (index == MaxEmojiResults)
                {
                    break;
                }

                // Nothing typed: the grid shows the everyday set only. The
                // rest of the standard set is reachable by searching.
                var wanted = query.Length == 0 ? item.IsCommon : item.Matches(query);
                if (!wanted)
                {
                    continue;
                }

                while (index < shown.Count && !ReferenceEquals(shown[index], item))
                {
                    shown.RemoveAt(index);
                }

                if (index == shown.Count)
                {
                    shown.Add(item);
                }
                index++;
            }

            while (shown.Count > index)
            {
                shown.RemoveAt(index);
            }
        }
    }

    /// <summary>Rebuilds the "most used" row from the saved tally, topped up from the defaults while it's still short.</summary>
    private void RefreshFrequentEmoji()
    {
        var names = Settings.EmojiUseCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .Take(FrequentEmojiCount)
            .ToList();

        foreach (var fallback in DefaultFrequentEmoji)
        {
            if (names.Count >= FrequentEmojiCount)
            {
                break;
            }
            if (!names.Contains(fallback))
            {
                names.Add(fallback);
            }
        }

        FrequentEmojiOptions.Clear();
        foreach (var name in names)
        {
            // A custom emoji that has since been deleted from the server —
            // or one whose list hasn't loaded yet — simply drops out of the
            // row rather than showing as a broken swatch.
            var item = _allStandardEmoji.FirstOrDefault(e => e.BaseName == name)
                ?? _allCustomEmoji.FirstOrDefault(e => e.BaseName == name);
            if (item is not null)
            {
                FrequentEmojiOptions.Add(item);
            }
        }

        OnPropertyChanged(nameof(ShowFrequentEmoji));

        // Only touched when the top five actually changed: every visible
        // message row draws these, and rebuilding them on each pick would
        // repaint the whole list for nothing.
        var top = FrequentEmojiOptions.Take(HoverEmojiCount).ToList();
        if (!top.SequenceEqual(HoverEmojiOptions))
        {
            HoverEmojiOptions.Clear();
            foreach (var item in top)
            {
                HoverEmojiOptions.Add(item);
            }
        }
    }

    /// <summary>
    /// Counts one pick. The tally is kept per toneless emoji, so switching
    /// your skin-tone preference doesn't split your own history in two and
    /// leave the row looking reset.
    /// </summary>
    private void RecordEmojiUse(string emojiName)
    {
        var key = EmojiShortcodes.IsKnown(emojiName) ? EmojiShortcodes.StripTone(emojiName) : emojiName;
        Settings.EmojiUseCounts.TryGetValue(key, out var count);
        Settings.EmojiUseCounts[key] = count + 1;

        // The dictionary is mutated in place, so nothing has been raised —
        // this is what gets the new tally written to settings.json.
        Settings.NotifyEmojiUsageChanged();
        RefreshFrequentEmoji();
    }

    /// <summary>Rebuilds one message's reactions from a freshly re-fetched post, wherever that message is currently shown.</summary>
    private void ApplyUpdatedReactions(string postId, PostDto updatedPost)
    {
        MessageRowsChanging?.Invoke(this, EventArgs.Empty);
        var fresh = BuildReactions(updatedPost);

        void Apply(MessageItem? item)
        {
            if (item is null || item.Id != postId)
            {
                return;
            }
            item.Reactions.Clear();
            foreach (var r in fresh)
            {
                item.Reactions.Add(r);
            }
            item.NotifyReactionsChanged();
        }

        foreach (var message in Messages)
        {
            Apply(message);
        }
        foreach (var reply in ThreadReplies)
        {
            Apply(reply);
        }
        Apply(ThreadRootMessage);
    }

    /// <summary>
    /// Cache-first, then network — loaded once per session, the first time
    /// either the picker opens or a message with a custom-emoji reaction is
    /// built. The task itself (not just a bool flag) is cached so that
    /// several callers racing to trigger the first load all await the same
    /// in-flight work instead of some of them reading name/id data that
    /// isn't there yet.
    /// </summary>
    private Task EnsureCustomEmojiLoadedAsync() => _customEmojiLoadTask ??= LoadCustomEmojiListAsync();

    private async Task LoadCustomEmojiListAsync()
    {
        try
        {
            PopulateCustomEmojiOptions(await _service.GetCachedCustomEmojiAsync());
        }
        catch (Exception ex)
        {
            // A cold cache just means the list starts empty until the network call below lands.
            CrashLogger.Write("custom emoji: cached list read failed", ex);
        }

        try
        {
            var emoji = await _service.GetCustomEmojiAsync(_session.BaseUrl, _session.Token);
            CrashLogger.Write("custom emoji: network list", $"{emoji.Count} emoji: {string.Join(", ", emoji.Select(e => e.Name))}");
            PopulateCustomEmojiOptions(emoji);
        }
        catch (Exception ex)
        {
            // Offline or the server rejected it — the cached (possibly empty) list stands.
            CrashLogger.Write("custom emoji: network list fetch failed", ex);
        }
    }

    private void PopulateCustomEmojiOptions(List<CustomEmojiDto> emoji)
    {
        _allCustomEmoji.Clear();
        _customEmojiIdByName.Clear();
        foreach (var e in emoji)
        {
            _customEmojiIdByName[e.Name] = e.Id;
            var item = EmojiPickerItem.Custom(e.Name, e.Id);
            _allCustomEmoji.Add(item);
            if (_emojiSwatchesWanted)
            {
                _ = LoadCustomEmojiImageAsync(item);
            }
        }

        // The list arrives twice — once from the cache, once from the network
        // — and a custom emoji may well be among the most-used, so both the
        // grid and the top row are rebuilt each time rather than only once.
        RefreshEmojiResults();
        RefreshFrequentEmoji();
    }

    /// <summary>Downloads (or reads back from disk, once cached by the core) one custom emoji's image off the UI thread.</summary>
    private async Task LoadCustomEmojiImageAsync(EmojiPickerItem item)
    {
        if (item.EmojiId is not null)
        {
            item.Image = await GetCustomEmojiBitmapAsync(item.EmojiId);
        }
    }

    /// <summary>
    /// Fetches the picture for a custom emoji someone typed into a message.
    /// Goes through the same name-to-id table and the same bitmap cache as
    /// the reactions and the picker, so an emoji that appears in all three
    /// is downloaded and decoded once for the whole session.
    ///
    /// A name that resolves to nothing is left alone: it stays on screen as
    /// the ":shortcode:" that was typed, which is both the honest rendering
    /// and what the message looked like before any of this.
    /// </summary>
    private async Task ResolveTextEmojiAsync(CustomEmojiSegment segment)
    {
        await EnsureCustomEmojiLoadedAsync();
        if (_customEmojiIdByName.TryGetValue(segment.EmojiName, out var emojiId))
        {
            segment.Image = await GetCustomEmojiBitmapAsync(emojiId);
        }
    }

    /// <summary>
    /// Resolves a message reaction's emoji, if it's not one of the standard
    /// set — almost always a server custom emoji, whose image is fetched
    /// (and shared with the picker's own swatch, via the same bitmap cache)
    /// rather than the ":name:" text fallback staying up forever.
    /// </summary>
    private async Task ResolveReactionImageAsync(ReactionItem reaction)
    {
        if (EmojiShortcodes.IsKnown(reaction.EmojiName))
        {
            return;
        }

        await EnsureCustomEmojiLoadedAsync();
        // A reaction not found here is completely normal — most reactions use
        // a standard emoji EmojiShortcodes doesn't happen to list by name,
        // not a real custom-server one — so it stays as the ":name:" text
        // fallback with nothing logged. (This used to log unconditionally,
        // rebuilding and disk-writing the full ~200-name known list on every
        // occurrence — for a channel with many such reactions, that alone
        // was a significant, entirely avoidable source of per-render lag.)
        if (_customEmojiIdByName.TryGetValue(reaction.EmojiName, out var emojiId))
        {
            reaction.Image = await GetCustomEmojiBitmapAsync(emojiId);
        }
    }

    /// <summary>
    /// Shared by every kind of image fetch (custom emoji, avatars): opening
    /// a channel with a lot of reaction/author variety used to fire one
    /// fetch per distinct image all at once — dozens of simultaneous new
    /// connections, each paying its own connection-setup cost, which in
    /// aggregate was slow enough to delay unrelated concurrent work sharing
    /// the same pool (the channel's own message fetch included). Capping how
    /// many run at a time keeps images loading, just a little more gradually,
    /// without that contention.
    /// </summary>
    private readonly SemaphoreSlim _imageFetchThrottle = new(3);

    /// <summary>
    /// Shared by the picker's swatches and message reactions so the same
    /// custom emoji's image is only ever downloaded/decoded once per session.
    ///
    /// A fifth of a typical server's custom emoji are animated GIFs, and this
    /// draws the first frame of one and leaves it there. That is a deliberate
    /// choice, not an oversight: animating them means a running clock per
    /// emoji, with a conversation showing dozens at once, and every decoded
    /// frame is native memory this would have to release by hand as they
    /// scroll away. Both are exactly what this app exists to avoid. Anyone
    /// picking this up again should start by pausing anything off screen and
    /// capping how many run at once — or leave it be.
    /// </summary>
    private async Task<Bitmap?> GetCustomEmojiBitmapAsync(string emojiId)
    {
        if (_customEmojiImageCache.TryGet(emojiId, out var cached))
        {
            return cached;
        }
        await _imageFetchThrottle.WaitAsync();
        try
        {
            // Another waiter may have fetched this same emoji while we were queued.
            if (_customEmojiImageCache.TryGet(emojiId, out cached))
            {
                return cached;
            }
            var path = await _service.GetEmojiImagePathAsync(_session.BaseUrl, _session.Token, emojiId);
            var scaling = DisplayScaling;
            Bitmap bitmap;
            try
            {
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToFit(path, CustomEmojiDisplaySize, scaling));
            }
            catch (Exception ex)
            {
                // A cached file that fails to decode is almost certainly left over
                // from an earlier race between two concurrent downloads of the same
                // emoji (fixed on the core side, but an already-corrupted file on
                // disk stays corrupted forever otherwise) — delete it and let the
                // core fetch a fresh copy once rather than failing on this emoji
                // for the rest of the session.
                CrashLogger.Write($"custom emoji: decode failed for {emojiId} at {path}, retrying once", ex);
                TryDeleteFile(path);
                path = await _service.GetEmojiImagePathAsync(_session.BaseUrl, _session.Token, emojiId);
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToFit(path, CustomEmojiDisplaySize, scaling));
            }
            _customEmojiImageCache.Add(emojiId, bitmap);
            return bitmap;
        }
        catch (Exception ex)
        {
            // That one swatch/reaction just stays blank — not worth surfacing as an app-wide error.
            CrashLogger.Write($"custom emoji: gave up on {emojiId}", ex);
            return null;
        }
        finally
        {
            _imageFetchThrottle.Release();
        }
    }

    /// <summary>Same shape as GetCustomEmojiBitmapAsync, for a user's profile picture — shared cache/throttle, keyed by user id instead of emoji id.</summary>
    private async Task<Bitmap?> GetAvatarBitmapAsync(string userId)
    {
        if (_avatarImageCache.TryGet(userId, out var cached))
        {
            return cached;
        }
        await _imageFetchThrottle.WaitAsync();
        try
        {
            if (_avatarImageCache.TryGet(userId, out cached))
            {
                return cached;
            }
            var path = await _service.GetUserAvatarPathAsync(_session.BaseUrl, _session.Token, userId);
            var scaling = DisplayScaling;
            Bitmap bitmap;
            try
            {
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToFit(path, AvatarDisplaySize, scaling));
            }
            catch (Exception ex)
            {
                // Same reasoning as GetCustomEmojiBitmapAsync: a corrupt cached
                // file from an earlier interrupted download stays corrupt
                // forever otherwise — delete it and retry once.
                CrashLogger.Write($"avatar: decode failed for {userId} at {path}, retrying once", ex);
                TryDeleteFile(path);
                path = await _service.GetUserAvatarPathAsync(_session.BaseUrl, _session.Token, userId);
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToFit(path, AvatarDisplaySize, scaling));
            }
            _avatarImageCache.Add(userId, bitmap);
            return bitmap;
        }
        catch (Exception ex)
        {
            // That one avatar just stays the colored-initials fallback.
            CrashLogger.Write($"avatar: gave up on {userId}", ex);
            return null;
        }
        finally
        {
            _imageFetchThrottle.Release();
        }
    }

    /// <summary>
    /// Link-preview pictures that could not be had, and when that was found out.
    /// Every rebuild of the message list makes new cards that ask for their
    /// picture again, and a picture the site refuses (hotlink protection, a
    /// preview that has since gone) was requested from that site once per
    /// rebuild — a dozen times in a session for the same one, in the log.
    /// Remembered here so a failure is asked about again later, not at once.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _linkPreviewImageFailures = new();

    /// <summary>A site that answered "no" (a 4xx) is unlikely to change its mind soon; a connection that failed may well work in a minute.</summary>
    private static readonly TimeSpan LinkPreviewRetryAfterRefusal = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan LinkPreviewRetryAfterFailure = TimeSpan.FromMinutes(1);

    private bool LinkPreviewImageRecentlyFailed(string url) =>
        _linkPreviewImageFailures.TryGetValue(url, out var retryNotBefore) && DateTime.UtcNow < retryNotBefore;

    private void RememberLinkPreviewImageFailure(string url, Exception failure)
    {
        // The core words a refusal by a website "(HTTP 403)" — see fetch_external_bytes.
        var refused = failure is MattermostServiceException && failure.Message.Contains("(HTTP 4", StringComparison.Ordinal);
        if (_linkPreviewImageFailures.Count > 500)
        {
            _linkPreviewImageFailures.Clear();
        }
        _linkPreviewImageFailures[url] = DateTime.UtcNow + (refused ? LinkPreviewRetryAfterRefusal : LinkPreviewRetryAfterFailure);
    }

    /// <summary>Same shape as GetAvatarBitmapAsync, for a link preview's og:image — cached per source URL rather than per user id.</summary>
    private async Task<Bitmap?> GetLinkPreviewImageBitmapAsync(string url)
    {
        if (_linkPreviewImageCache.TryGet(url, out var cached))
        {
            return cached;
        }
        if (LinkPreviewImageRecentlyFailed(url))
        {
            return null;
        }
        await _imageFetchThrottle.WaitAsync();
        try
        {
            if (_linkPreviewImageCache.TryGet(url, out cached))
            {
                return cached;
            }
            var path = await _service.GetLinkPreviewImagePathAsync(url);
            var scaling = DisplayScaling;
            Bitmap bitmap;
            try
            {
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToCover(path, LinkPreviewImageWidth, LinkPreviewImageHeight, scaling));
            }
            catch (Exception ex)
            {
                CrashLogger.Write($"link preview: decode failed for {CrashLogger.UrlForLog(url)}, retrying once", ex);
                TryDeleteFile(path);
                path = await _service.GetLinkPreviewImagePathAsync(url);
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToCover(path, LinkPreviewImageWidth, LinkPreviewImageHeight, scaling));
            }
            _linkPreviewImageCache.Add(url, bitmap);
            return bitmap;
        }
        catch (Exception ex)
        {
            // That one preview just shows without an image.
            CrashLogger.Write($"link preview: gave up on {CrashLogger.UrlForLog(url)}", ex);
            RememberLinkPreviewImageFailure(url, ex);
            return null;
        }
        finally
        {
            _imageFetchThrottle.Release();
        }
    }

    /// <summary>
    /// A message's first "opengraph" embed (its data.title/description/
    /// image), if the server generated one — null for a message with no
    /// link, or one whose link had nothing useful to show. The image (if
    /// any) resolves asynchronously afterward; the card itself always
    /// reserves the same fixed-height area for it up front (see
    /// MainWindow.axaml) so that arriving later never changes this row's
    /// height — the same virtualized-list jump concern as everywhere else
    /// something resolves after the initial paint.
    /// </summary>
    private LinkPreviewItem? BuildLinkPreview(PostDto post)
    {
        var embed = post.Metadata.Embeds.FirstOrDefault(e => e.Type == "opengraph" && e.Data is not null);
        if (embed?.Data is not { } data)
        {
            return null;
        }
        var image = data.Images.FirstOrDefault();
        var imageUrl = image is null ? "" : (string.IsNullOrEmpty(image.SecureUrl) ? image.Url : image.SecureUrl);
        if (data.Title.Length == 0 && data.Description.Length == 0 && imageUrl.Length == 0)
        {
            return null;
        }

        var item = new LinkPreviewItem
        {
            Url = embed.Url,
            Title = data.Title,
            Description = data.Description,
            SiteName = data.SiteName,
            ImageUrl = imageUrl,
            // Not fetched here: the card asks the first time it's actually
            // shown (see LinkPreviewItem.ImageSource).
            ImageResolver = ResolveLinkPreviewImageAsync,
        };
        return item;
    }

    private async Task ResolveLinkPreviewImageAsync(LinkPreviewItem item)
    {
        // The request arrives from inside a binding reading ImageSource; a
        // cached image would otherwise be assigned back to that same property
        // before the read has even returned.
        await Task.Yield();

        // With previews switched off the card isn't visible — its row still
        // binds, but downloading and decoding an image nobody can see is
        // exactly the waste this is here to remove.
        if (!Settings.ShowLinkPreviews)
        {
            item.ForgetImageRequest();
            return;
        }

        if (await GetLinkPreviewImageBitmapAsync(item.ImageUrl) is { } bitmap)
        {
            item.ImageSource = bitmap;
        }
    }

    /// <summary>Previews were just switched back on: cards already on screen ask for the images they skipped.</summary>
    private void RequestSkippedLinkPreviewImages()
    {
        foreach (var message in Messages)
        {
            message.LinkPreview?.RequestImageAgain();
        }
        foreach (var reply in ThreadReplies)
        {
            reply.LinkPreview?.RequestImageAgain();
        }
        ThreadRootMessage?.LinkPreview?.RequestImageAgain();
    }

    [RelayCommand]
    private void ToggleLinkPreviews() => Settings.ShowLinkPreviews = !Settings.ShowLinkPreviews;

    [RelayCommand]
    private void ToggleColoredAuthorNames() => Settings.ColoredAuthorNames = !Settings.ColoredAuthorNames;

    [RelayCommand]
    private void ToggleClickOpensThread() => Settings.ClickOpensThread = !Settings.ClickOpensThread;

    /// <summary>
    /// A plain click on a message of the conversation, with "Ouvrir le fil
    /// d'un clic" on: opens its thread as the reply button would. Leaves an
    /// already open thread alone rather than repainting it.
    /// </summary>
    public void OpenThreadFromMessageClick(MessageItem message)
    {
        if (!Settings.ClickOpensThread || message.IsPending)
        {
            return;
        }
        var rootId = message.ReplyTargetId;
        if (IsThreadOpen && _openThreadRootId == rootId)
        {
            return;
        }
        OpenThreadCommand.Execute(rootId);
    }

    [RelayCommand]
    private void TogglePerformanceMode() => Settings.PerformanceMode = !Settings.PerformanceMode;

    [RelayCommand]
    private void ToggleOriginalNameTips() => Settings.ShowOriginalNameTips = !Settings.ShowOriginalNameTips;

    [RelayCommand]
    private void ToggleReducedContrast() => Settings.ReducedContrast = !Settings.ReducedContrast;

    [RelayCommand]
    private void ToggleSoundForAllMessages() => Settings.SoundForAllMessages = !Settings.SoundForAllMessages;

    /// <summary>Fire-and-forget from a message's construction — resolves the author's real avatar in the background and applies it once ready, without holding up painting the message itself.</summary>
    private async Task ResolveMessageAvatarAsync(MessageItem item, string userId)
    {
        if (await GetAvatarBitmapAsync(userId) is { } bitmap)
        {
            item.AvatarImageBrush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        }
    }

    private async Task ResolveMyAvatarAsync()
    {
        if (await GetAvatarBitmapAsync(_session.User.Id) is { } bitmap)
        {
            MyAvatarImageBrush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        }
    }

    /// <summary>Same as ResolveMessageAvatarAsync, for a DM sidebar row's other participant.</summary>
    private async Task ResolveDirectMessageAvatarAsync(DirectMessageItem item, string userId)
    {
        if (await GetAvatarBitmapAsync(userId) is { } bitmap)
        {
            item.AvatarImageBrush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup — if this fails, the retry below will just fail too, same as before.
        }
    }

    [RelayCommand]
    private void SetTheme(AppThemeMode mode) => Settings.ThemeMode = mode;

    [RelayCommand]
    private void SetAccent(AppAccent accent) => Settings.Accent = accent;

    [RelayCommand]
    private void SetAutumnAccent(AutumnAccent accent) => Settings.AutumnAccent = AutumnAccents.Known(accent);

    [RelayCommand]
    private void ToggleThemeMenu() => IsThemeMenuOpen = !IsThemeMenuOpen;

    /// <summary>
    /// Leaves the menu open on purpose: people rarely like the first theme
    /// they try, and the whole window repaints behind the menu, so they can
    /// go down the list one click at a time. A click anywhere else closes it.
    /// </summary>
    [RelayCommand]
    private void SetNamedTheme(AppNamedTheme theme) => Settings.NamedTheme = theme;

    // The menu is a popup of its own: left open, it would stay on screen
    // after the settings window it belongs to has gone.
    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (!value)
        {
            IsThemeMenuOpen = false;
            IsSoundMenuOpen = false;
        }
    }

    [RelayCommand]
    private void SetLanguage(AppLanguage language) => Settings.Language = language;

    private void RefreshLanguageSelection()
    {
        foreach (var option in LanguageOptions)
        {
            option.IsSelected = option.Language == Settings.Language;
        }
    }

    /// <summary>
    /// Switches the interface language on the spot. Everything the windows
    /// word themselves follows Loc on its own; this rewords what was put
    /// into words here, in code, and is already on screen — the same walk
    /// over already-built items as ApplyTheme, for the same reason: without
    /// it, the new language would only show up as things got rebuilt.
    ///
    /// The typing indicator isn't touched: it is re-worded on every poll
    /// tick anyway. The author names of a few rare fallbacks ("Unknown user")
    /// stay as they were until the conversation is next reloaded.
    /// </summary>
    private void ApplyLanguage()
    {
        Loc.Instance.SetLanguage(Settings.Language);
        RefreshLanguageSelection();

        foreach (var option in ThemeOptions)
        {
            option.RefreshLanguage();
        }
        foreach (var option in AccentOptions)
        {
            option.RefreshLanguage();
        }
        foreach (var option in AutumnAccentOptions)
        {
            option.RefreshLanguage();
        }
        foreach (var option in NamedThemeOptions)
        {
            option.RefreshLanguage();
        }
        OnPropertyChanged(nameof(NamedThemeHint));
        foreach (var option in FontChoiceOptions)
        {
            option.RefreshLanguage();
        }
        foreach (var option in EmojiStyleOptions)
        {
            option.RefreshLanguage();
        }
        foreach (var option in NotificationSoundOptions)
        {
            option.RefreshLanguage();
        }
        // The decimal separator changes with the language: 15,5 / 15.5.
        OnPropertyChanged(nameof(MessageFontSizeLabel));
        OnPropertyChanged(nameof(MessageFontSizeHint));
        foreach (var option in SkinToneOptions)
        {
            option.RefreshLanguage();
        }

        OnPropertyChanged(nameof(MyStatusLabel));
        OnPropertyChanged(nameof(EmojiPickerTitle));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(ThreadReplyCountLabel));

        foreach (var channel in Channels.Concat(FavoriteChannels))
        {
            channel.RefreshLanguage();
        }
        foreach (var dm in DirectMessages.Concat(FavoriteDirectMessages))
        {
            dm.RefreshLanguage();
        }
        foreach (var message in Messages.Concat(ThreadReplies))
        {
            message.RefreshLanguage();
        }
        ThreadRootMessage?.RefreshLanguage();
        RefreshDateSeparatorLabels();

        foreach (var channel in BrowseChannelResults)
        {
            channel.RefreshLanguage();
        }
        RefreshUpdateTexts();

        // Result rows carry their dates already worded; searching again is
        // the simplest way to reword them, and starts from the cache.
        if (HasSearched)
        {
            _ = RunSearchAsync();
        }
    }

    /// <summary>
    /// Re-resolves the palette against the OS setting. Called when Windows
    /// flips light/dark underneath a "System" preference — a no-op for an
    /// explicit Clair/Sombre choice, so it's safe to wire unconditionally.
    /// </summary>
    public void RefreshSystemTheme()
    {
        if (Settings.ThemeMode == AppThemeMode.System)
        {
            ApplyTheme();
        }
    }

    /// <summary>
    /// Applies the active palette: updates the shared color tokens, the
    /// picker selection states, and repaints every already-built item
    /// (channels, DMs, messages, reactions) so the change is visible
    /// immediately rather than only on the next natural refresh. Also tells
    /// MainWindow to swap the window-resource palette and shape tokens.
    /// </summary>
    private void ApplyTheme()
    {
        ColorTokens.ApplyTheme(
            ThemeDefinition.Resolve(Settings.ThemeMode, SystemTheme.PrefersDark, Settings.ReducedContrast, Settings.Accent, Settings.NamedTheme, Settings.AutumnAccent));

        foreach (var option in ThemeOptions)
        {
            option.IsSelected = option.Mode == Settings.ThemeMode;
            option.RefreshColors();
        }

        foreach (var option in AccentOptions)
        {
            option.IsSelected = option.Accent == Settings.Accent;
            option.RefreshColors();
        }
        var autumnAccent = AutumnAccents.Known(Settings.AutumnAccent);
        foreach (var option in AutumnAccentOptions)
        {
            option.IsSelected = option.Accent == autumnAccent;
        }
        Settings.RefreshColors();

        // The "Almatter", "Salon", "Graphite", "Sapin" and "Cadran" rows preview their palette as
        // the user's settings make it, whichever theme is in force right now.
        var almatterPalette = ThemeDefinition.Resolve(Settings.ThemeMode, SystemTheme.PrefersDark, Settings.ReducedContrast, Settings.Accent);
        var salonPalette = ThemeDefinition.Resolve(Settings.ThemeMode, SystemTheme.PrefersDark, Settings.ReducedContrast,
            named: AppNamedTheme.Salon);
        var graphitePalette = ThemeDefinition.Resolve(Settings.ThemeMode, SystemTheme.PrefersDark, Settings.ReducedContrast,
            named: AppNamedTheme.Graphite);
        var sapinPalette = ThemeDefinition.Resolve(Settings.ThemeMode, SystemTheme.PrefersDark, Settings.ReducedContrast,
            named: AppNamedTheme.Sapin);
        var cadranPalette = ThemeDefinition.Resolve(Settings.ThemeMode, SystemTheme.PrefersDark, Settings.ReducedContrast,
            named: AppNamedTheme.Cadran);
        var selectedTheme = IsNamedThemeActive || IsSalonThemeActive || IsGraphiteThemeActive || IsSapinThemeActive || IsCadranThemeActive
            ? Settings.NamedTheme : AppNamedTheme.None;
        foreach (var option in NamedThemeOptions)
        {
            option.IsSelected = option.Theme == selectedTheme;
            option.RefreshColors(option.Theme switch
            {
                AppNamedTheme.Salon => salonPalette,
                AppNamedTheme.Graphite => graphitePalette,
                AppNamedTheme.Sapin => sapinPalette,
                AppNamedTheme.Cadran => cadranPalette,
                _ => almatterPalette,
            }, autumnAccent);
        }
        OnPropertyChanged(nameof(IsAutumnThemeActive));
        OnPropertyChanged(nameof(IsNamedThemeActive));
        OnPropertyChanged(nameof(IsSalonThemeActive));
        OnPropertyChanged(nameof(IsGraphiteThemeActive));
        OnPropertyChanged(nameof(IsSapinThemeActive));
        OnPropertyChanged(nameof(IsCadranThemeActive));
        OnPropertyChanged(nameof(ShowModeAndContrast));
        OnPropertyChanged(nameof(ShowMode));
        OnPropertyChanged(nameof(ShowAccentOptions));
        OnPropertyChanged(nameof(CurrentNamedThemeOption));
        OnPropertyChanged(nameof(NamedThemeHint));

        foreach (var option in SkinToneOptions)
        {
            option.RefreshColors();
        }

        OnPropertyChanged(nameof(MyPresenceBrush));

        foreach (var channel in Channels.Concat(FavoriteChannels))
        {
            channel.RefreshColors();
        }
        foreach (var dm in DirectMessages.Concat(FavoriteDirectMessages))
        {
            dm.RefreshColors();
        }
        foreach (var message in Messages)
        {
            RefreshMessageColors(message);
        }
        foreach (var reply in ThreadReplies)
        {
            RefreshMessageColors(reply);
        }
        if (ThreadRootMessage is not null)
        {
            RefreshMessageColors(ThreadRootMessage);
        }
        foreach (var fontChoice in FontChoiceOptions)
        {
            fontChoice.RefreshColors();
        }
        foreach (var emojiStyle in EmojiStyleOptions)
        {
            emojiStyle.RefreshColors();
        }
        foreach (var sound in NotificationSoundOptions)
        {
            sound.RefreshColors();
        }

        ThemeResourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The row's own tint is a DynamicResource on a style class, so only the reaction pills and the presence dot (which hold real brushes) need repainting.</summary>
    private static void RefreshMessageColors(MessageItem message)
    {
        foreach (var reaction in message.Reactions)
        {
            reaction.RefreshColors();
        }
        message.RefreshPresence();
        message.RefreshAuthorColor();
    }

    private void RefreshFontSizeSelection()
    {
        OnPropertyChanged(nameof(MessageFontSizeLabel));
        OnPropertyChanged(nameof(IsMessageFontSizeNormal));
        OnPropertyChanged(nameof(CanDecreaseMessageFontSize));
        OnPropertyChanged(nameof(CanIncreaseMessageFontSize));
    }

    private void RefreshFontChoiceSelection()
    {
        foreach (var option in FontChoiceOptions)
        {
            option.IsSelected = option.Choice == Settings.FontChoice;
        }
    }

    [RelayCommand]
    private void SetFontChoice(AppFontChoice choice) => Settings.FontChoice = choice;

    private void RefreshEmojiStyleSelection()
    {
        foreach (var option in EmojiStyleOptions)
        {
            option.IsSelected = option.Style == Settings.EmojiStyle;
        }
    }

    [RelayCommand]
    private void SetEmojiStyle(AppEmojiStyle style) => Settings.EmojiStyle = style;

    private void RefreshNotificationSoundSelection()
    {
        foreach (var option in NotificationSoundOptions)
        {
            option.IsSelected = option.Sound == Settings.NotificationSound;
        }
        OnPropertyChanged(nameof(CurrentNotificationSoundOption));
    }

    [RelayCommand]
    private void ToggleSoundMenu() => IsSoundMenuOpen = !IsSoundMenuOpen;

    /// <summary>Closes the menu; the play button beside it is how to hear the choice.</summary>
    [RelayCommand]
    private void SetNotificationSound(AppNotificationSound sound)
    {
        Settings.NotificationSound = sound;
        IsSoundMenuOpen = false;
    }

    [RelayCommand]
    private void PlayNotificationSound() => NotificationSounds.Preview(Settings.NotificationSound);

    [RelayCommand]
    private void CloseThread()
    {
        _openThreadRootId = null;
        _openThreadChannelId = null;
        IsThreadOpen = false;
        ThreadRootMessage = null;
        ThreadReplies.Clear();
        _lastRenderedThreadKeys = [];
        _lastRenderedThreadRootKey = "";
    }

    private async Task<bool> TryPaintThreadFromCacheAsync(string rootId)
    {
        try
        {
            var posts = await _service.GetCachedThreadAsync(rootId);
            if (posts.Count == 0)
            {
                return false;
            }
            await PopulateThreadAsync(posts);
            await AppendPendingOutboxAsync(ThreadReplies, posts[0].ChannelId, rootId);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>`posts` is the root plus its replies, oldest first — the root sorts first since replies must come after it.</summary>
    private async Task PopulateThreadAsync(List<PostDto> posts)
    {
        var authorIds = posts.Select(p => p.UserId).Distinct();
        var authors = (await _service.GetCachedUsersAsync(authorIds)).ToDictionary(u => u.Id);
        if (authors.Count < authorIds.Count())
        {
            // Cache didn't have everyone yet (e.g. this thread was never fetched before) — resolve for real.
            var missing = authorIds.Where(id => !authors.ContainsKey(id));
            foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, missing))
            {
                authors[user.Id] = user;
            }
        }
        await AddLinkedMessageAuthorsAsync(posts, authors);

        // `dayBefore` is kept separate from `previous` because the two answer
        // different questions: `previous` drives grouping and deliberately
        // excludes the root (a reply always gets its own header), while the
        // date separator must still compare the first reply against the
        // root's day, or an old thread answered today shows no date change.
        MessageItem ToMessageItem(PostDto post, MessageItem? previous, long? dayBefore)
        {
            authors.TryGetValue(post.UserId, out var author);
            var item = new MessageItem
            {
                Id = post.Id,
                AuthorUserId = post.UserId,
                AuthorName = author?.DisplayName ?? Loc.S.UnknownUser,
                AuthorInitials = author?.Initials ?? "?",
                AvatarHex = AvatarColorFor(post.UserId),
                TimeLabel = FormatTime(post.CreateAt),
                CreateAtMillis = post.CreateAt,
                Text = post.Message,
                IsMine = post.UserId == _session.User.Id,
                MentionsMe = post.UserId != _session.User.Id && MentionTextHelper.MentionsUser(post.Message, _session.User.Username),
                IsEdited = post.EditAt > 0,
                LinkPreview = BuildLinkPreview(post),
                IsLinkPreviewCollapsed = _collapsedLinkPreviewPosts.Contains(post.Id),
                LinkedMessage = BuildLinkedMessage(post, authors),
                IsContinuation = IsContinuationOf(previous, post.UserId, post.CreateAt),
                DateSeparatorLabel = DateSeparatorFor(dayBefore, post.CreateAt),
                Reactions = BuildReactions(post),
                Attachments = BuildAttachments(post),
                IsPinned = post.IsPinned,
                EmojiImageResolver = ResolveTextEmojiAsync,
            };
            _ = ResolveMessageAvatarAsync(item, post.UserId);
            ApplyPresence(item);
            return item;
        }

        // The root never counts as a continuation of anything — it's always
        // shown with its own full header, visually separate from the reply list.
        ThreadRootMessage = ToMessageItem(posts[0], previous: null, dayBefore: null);
        _lastRenderedThreadRootKey = RenderKey(posts[0]);
        // The thread's own posts say which channel it is in, whatever the sidebar points at.
        _openThreadChannelId = posts[0].ChannelId;

        // Same reconciliation as the main message list, for the same two
        // reasons: not rebuilding every reply when one arrives, and being
        // able to tell an append from a repaint so the panel can follow the
        // newest reply only when the reader is already at the bottom.
        var replies = posts.Skip(1).ToList();
        var keys = replies.Select(RenderKey).ToList();

        while (ThreadReplies.Count > 0 && ThreadReplies[^1].IsPending)
        {
            ThreadReplies.RemoveAt(ThreadReplies.Count - 1);
        }

        var keptCount = 0;
        if (ThreadReplies.Count == _lastRenderedThreadKeys.Count
            && keys.Count >= ThreadReplies.Count
            && _lastRenderedThreadKeys.Select(PostIdOfKey).SequenceEqual(keys.Take(ThreadReplies.Count).Select(PostIdOfKey)))
        {
            keptCount = ThreadReplies.Count;
            for (var i = 0; i < keptCount; i++)
            {
                if (_lastRenderedThreadKeys[i] == keys[i])
                {
                    continue;
                }
                if (EditPartOfKey(_lastRenderedThreadKeys[i]) != EditPartOfKey(keys[i]))
                {
                    ThreadReplies[i].ApplyEditedText(replies[i].Message);
                }
                if (PinnedPartOfKey(_lastRenderedThreadKeys[i]) != PinnedPartOfKey(keys[i]))
                {
                    ThreadReplies[i].IsPinned = replies[i].IsPinned;
                }
                if (ReactionPartOfKey(_lastRenderedThreadKeys[i]) != ReactionPartOfKey(keys[i]))
                {
                    ReplaceReactionsInPlace(ThreadReplies[i], replies[i]);
                }
            }
        }
        else
        {
            ThreadReplies.Clear();
        }

        _lastRenderedThreadKeys = keys;

        var appended = false;
        MessageItem? previousReply = ThreadReplies.Count > 0 ? ThreadReplies[^1] : null;
        foreach (var reply in replies.Skip(keptCount))
        {
            appended = true;
            var item = ToMessageItem(reply, previousReply, previousReply?.CreateAtMillis ?? ThreadRootMessage?.CreateAtMillis);
            ThreadReplies.Add(item);
            previousReply = item;
        }

        if (appended && keptCount > 0)
        {
            ThreadRepliesAppended?.Invoke(this, EventArgs.Empty);
        }

        // A thread can easily be answered by people who never appear in the
        // channel's loaded window, so it asks for its own unknown authors.
        _ = EnsurePresenceForLoadedAuthorsAsync();
    }

    private async Task<bool> TryLoadFromCacheAsync()
    {
        try
        {
            var team = (await _service.GetCachedTeamsAsync()).FirstOrDefault();
            if (team is null)
            {
                return false;
            }
            _teamId = team.Id;
            _teamUrlName = team.Name;

            try
            {
                _favoriteChannelIds = (await _service.GetCachedFavoritesAsync()).ToHashSet();
            }
            catch
            {
                // A cold cache just starts empty — the network refresh below fills it in.
            }

            try
            {
                _channelAliases = new(await _service.GetCachedChannelAliasesAsync());
            }
            catch
            {
                // Same: the network refresh fills it in.
            }

            var allChannels = await _service.GetCachedChannelsAsync(team.Id);
            _loadedChannels = allChannels;

            var visibleChannels = VisibleChannelsSorted(allChannels);
            var firstChannel = visibleChannels.FirstOrDefault();
            if (firstChannel is null)
            {
                return false;
            }

            // Reopen on whatever was being read last time, when it's still
            // there. Checked against every channel, not just the public and
            // private ones, since it could well be a direct message.
            var target = _activeChannelId is not null && allChannels.Any(c => c.Id == _activeChannelId)
                ? allChannels.First(c => c.Id == _activeChannelId)
                : firstChannel;

            TeamName = team.DisplayName;
            PopulateChannels(visibleChannels, target.Id);
            await PopulateDirectMessagesAsync(allChannels, allowNetwork: false);
            ShowActiveChannelName(target);
            TypingIndicatorText = "";
            _activeChannelId = target.Id;
            // Also recorded here, not just on an explicit click: otherwise a
            // session where the user never switched channels would forget
            // what they were reading, and the fallback would silently
            // replace a remembered channel that has genuinely gone away.
            Settings.RememberLastChannel(_session.AccountId, target.Id);
            MarkChannelViewed(target.Id);

            return await TryPaintMessagesFromCacheAsync(target.Id);
        }
        catch
        {
            // A cold cache (or a read glitch) just means we fall through to the network path.
            return false;
        }
    }

    private async Task<bool> TryPaintMessagesFromCacheAsync(string channelId)
    {
        try
        {
            // Posts and outbox are independent reads — fetch them concurrently
            // instead of paying for two sequential FFI round trips.
            var postsTask = _service.GetCachedPostsAsync(channelId);
            var outboxTask = _service.GetCachedOutboxAsync();
            await Task.WhenAll(postsTask, outboxTask);
            var posts = postsTask.Result;
            var outbox = outboxTask.Result;
            var hasPending = outbox.Any(o => o.ChannelId == channelId && o.RootId is null);
            if (posts.Count == 0 && !hasPending)
            {
                return false;
            }
            var authorIds = posts.Select(p => p.UserId).Distinct();
            var authors = (await _service.GetCachedUsersAsync(authorIds)).ToDictionary(u => u.Id);
            await PopulateMessagesWithOutboxAsync(channelId, posts, authors, outbox);
            ScrollMessagesToEndRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RefreshFromNetworkAsync()
    {
        var teams = await _service.GetTeamsAsync(_session.BaseUrl, _session.Token);
        var team = teams.FirstOrDefault();
        if (team is null)
        {
            throw new MattermostServiceException(Loc.S.NoTeamFound);
        }
        _teamId = team.Id;
        _teamUrlName = team.Name;
        TeamName = team.DisplayName;

        try
        {
            _favoriteChannelIds = (await _service.GetFavoritesAsync(_session.BaseUrl, _session.Token, _session.User.Id)).ToHashSet();
        }
        catch
        {
            // Favorites are a nice-to-have; don't let a failure here block loading channels themselves.
        }

        try
        {
            _channelAliases = new(await _service.GetChannelAliasesAsync(_session.BaseUrl, _session.Token, _session.User.Id));
        }
        catch
        {
            // Keeps whatever the cache gave: the server's own names are a fine fallback.
        }

        var allChannels = await _service.GetChannelsAsync(_session.BaseUrl, _session.Token, team.Id);
        _loadedChannels = allChannels;

        var visibleChannels = VisibleChannelsSorted(allChannels);
        var firstChannel = visibleChannels.FirstOrDefault();
        if (firstChannel is null)
        {
            throw new MattermostServiceException(Loc.S.NoChannelFound);
        }

        // Keep whatever channel the user is already looking at (they may have
        // clicked away from the first channel while this refresh was in flight) —
        // checked against every channel, not just public/private, since that
        // "current" channel could well be a DM.
        var targetChannelId = _activeChannelId is not null && allChannels.Any(c => c.Id == _activeChannelId)
            ? _activeChannelId
            : firstChannel.Id;
        var targetChannel = allChannels.First(c => c.Id == targetChannelId);

        PopulateChannels(visibleChannels, targetChannelId);
        await PopulateDirectMessagesAsync(allChannels, allowNetwork: true);
        ShowActiveChannelName(targetChannel);
        TypingIndicatorText = "";
        _activeChannelId = targetChannelId;
        Settings.RememberLastChannel(_session.AccountId, targetChannelId);
        MarkChannelViewed(targetChannelId);

        var posts = await _service.GetPostsAsync(_session.BaseUrl, _session.Token, targetChannelId);
        var authorIds = posts.Select(p => p.UserId).Distinct();
        var authors = (await _service.GetUsersAsync(_session.BaseUrl, _session.Token, authorIds))
            .ToDictionary(u => u.Id);

        if (targetChannelId == _activeChannelId)
        {
            var shown = await WithCachedHistoryAsync(targetChannelId, posts, authors);
            if (await PopulateMessagesWithOutboxAsync(targetChannelId, shown, authors))
            {
                ScrollMessagesToEndRequested?.Invoke(this, EventArgs.Empty);
            }
            await RefreshChannelStartAsync(targetChannelId);
        }
    }

    /// <summary>
    /// Keeps the sidebar's bold/badge state live: a message arriving via the
    /// WebSocket for a channel that isn't open right now only ever updates
    /// the cache (see almatter-core's ws.rs), never the sidebar directly —
    /// this is what actually notices and repaints it, cheaply skipped when
    /// nothing about any channel's counts has actually changed.
    /// </summary>
    private async Task RefreshChannelBadgesFromCacheAsync()
    {
        if (_teamId is null)
        {
            return;
        }

        var allChannels = await _service.GetCachedChannelsAsync(_teamId);
        var changed = allChannels.Count != _loadedChannels.Count || allChannels.Exists(c =>
        {
            var previous = _loadedChannels.FirstOrDefault(p => p.Id == c.Id);
            return previous is null
                || previous.TotalMsgCount != c.TotalMsgCount
                || previous.MsgCount != c.MsgCount
                || previous.MentionCount != c.MentionCount
                || previous.LastPostAt != c.LastPostAt
                // Renamed or given a new header live (channel_updated).
                || previous.DisplayName != c.DisplayName
                || previous.Header != c.Header;
        });
        if (!changed)
        {
            return;
        }

        _loadedChannels = allChannels;
        var visibleChannels = VisibleChannelsSorted(allChannels);

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            PopulateChannels(visibleChannels, _activeChannelId ?? "");
            await PopulateDirectMessagesAsync(allChannels, allowNetwork: false);
            // The open channel's title bar and header bubble follow a rename
            // or a new header; ShowActiveChannelName keeps its panels open.
            if (_activeChannelId is { } activeId && allChannels.FirstOrDefault(c => c.Id == activeId) is { } active)
            {
                ShowActiveChannelName(active);
            }
        });
    }

    private void PopulateChannels(List<ChannelDto> visibleChannels, string selectedChannelId)
    {
        Channels.Clear();
        var favorites = new List<ChannelItem>();
        foreach (var c in visibleChannels)
        {
            var isFavorite = _favoriteChannelIds.Contains(c.Id);
            var unreadCount = Math.Max(0, c.TotalMsgCount - c.MsgCount);
            var item = new ChannelItem
            {
                Id = c.Id,
                Name = AliasOr(c.Id, c.DisplayName),
                OriginalName = c.DisplayName,
                ShowOriginalNameTip = Settings.ShowOriginalNameTips,
                Kind = c.IsPrivate ? ChannelKind.Private : ChannelKind.Public,
                IsSelected = c.Id == selectedChannelId,
                IsFavorite = isFavorite,
                IsMuted = c.IsMuted,
                HasUnread = unreadCount > 0,
                MentionCount = (int)c.MentionCount,
            };
            if (isFavorite)
            {
                favorites.Add(item);
            }
            else
            {
                Channels.Add(item);
            }
        }

        FavoriteChannels.Clear();
        foreach (var item in OrderByFavoritePosition(favorites))
        {
            FavoriteChannels.Add(item);
        }
        OnPropertyChanged(nameof(HasFavorites));
        RefreshUnreadAggregates();
    }

    /// <summary>
    /// Clears a channel's unread badge the moment it's opened: zeroes it
    /// out locally (in the visible items and in the retained DTO, so a
    /// later repaint from already-loaded data — e.g. a favorite drag —
    /// doesn't resurrect the old count) immediately, then tells the server
    /// in the background so the next real fetch agrees.
    /// </summary>
    /// <param name="captureUnreadMarker">Ask the server when the reader last had this channel open before marking it read, to place the "Nouveau" rule (see ApplyNewMessagesMarker).</param>
    private void MarkChannelViewed(string channelId, bool captureUnreadMarker = false)
    {
        var dto = _loadedChannels.FirstOrDefault(c => c.Id == channelId);
        if (dto is not null)
        {
            dto.MsgCount = dto.TotalMsgCount;
            dto.MentionCount = 0;
        }

        foreach (var item in Channels.Concat(FavoriteChannels))
        {
            if (item.Id == channelId)
            {
                item.HasUnread = false;
                item.MentionCount = 0;
            }
        }
        foreach (var item in DirectMessages.Concat(FavoriteDirectMessages))
        {
            if (item.Id == channelId)
            {
                item.HasUnread = false;
                item.MentionCount = 0;
            }
        }

        RefreshUnreadAggregates();
        _ = captureUnreadMarker
            ? CaptureUnreadMarkerThenMarkViewedAsync(channelId)
            : MarkChannelViewedOnServerAsync(channelId);
    }

    /// <summary>The channel the "Nouveau" rule belongs to, and when its reader last had it open (ms since the epoch); null: no rule.</summary>
    private string? _unreadMarkerChannelId;
    private long? _unreadSince;

    /// <summary>
    /// Reads when the user last had the channel open — the server moves that
    /// to now as soon as it is marked read, so it has to be asked first —
    /// then marks it read. Without an answer (offline, refused) there is
    /// simply no rule; the channel is marked read either way.
    /// </summary>
    private async Task CaptureUnreadMarkerThenMarkViewedAsync(string channelId)
    {
        try
        {
            var since = await _service.GetLastViewedAtAsync(_session.BaseUrl, _session.Token, channelId);
            if (since > 0 && channelId == _activeChannelId && channelId == _unreadMarkerChannelId)
            {
                _unreadSince = since;
                ApplyNewMessagesMarker();
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("badges", $"could not read when {channelId} was last viewed: {ex.Message}");
        }
        await MarkChannelViewedOnServerAsync(channelId);
    }

    /// <summary>
    /// Puts the "Nouveau" rule above the first message someone else posted
    /// since the reader last had the channel open, and takes it off every
    /// other. It stays put while the channel is open, messages arriving
    /// meanwhile included, and goes when another channel is opened. Run
    /// whenever the message list changes, since the list can be painted
    /// before or after the server's answer.
    /// </summary>
    private void ApplyNewMessagesMarker()
    {
        MessageItem? first = null;
        if (_unreadSince is { } since && _unreadMarkerChannelId == _activeChannelId)
        {
            first = Messages.FirstOrDefault(m => m.CreateAtMillis > since && !m.IsMine && !m.IsPending);
        }
        foreach (var message in Messages)
        {
            message.IsFirstUnread = ReferenceEquals(message, first);
        }
    }

    /// <summary>Raised whenever aggregate unread state (see HasUnreadRegularMessages/TotalPriorityUnreadCount) might have changed — MainWindow's code-behind uses this to update the taskbar overlay badge, since that's a Win32 handle the ViewModel has no access to.</summary>
    public event EventHandler? UnreadBadgeStateChanged;

    /// <summary>True when some channel/DM has an unread message that isn't itself a mention/DM — those get the numbered badge instead, this one just a plain dot.</summary>
    public bool HasUnreadRegularMessages { get; private set; }

    /// <summary>Total unread mentions + DM messages across every channel/DM (Favoris included) — drives the taskbar's numbered overlay badge.</summary>
    public int TotalPriorityUnreadCount { get; private set; }

    private void RefreshUnreadAggregates()
    {
        var items = new List<IChannelListItem>();
        items.AddRange(Channels);
        items.AddRange(FavoriteChannels);
        items.AddRange(DirectMessages);
        items.AddRange(FavoriteDirectMessages);

        // A muted channel/DM keeps its own sidebar unread state (still
        // visible if you go look), it just never contributes to the
        // taskbar badge.
        var unmuted = items.Where(i => !i.IsMuted).ToList();
        HasUnreadRegularMessages = unmuted.Any(i => i.HasUnread && i.MentionCount == 0);
        TotalPriorityUnreadCount = unmuted.Sum(i => i.MentionCount);
        UnreadBadgeStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The sidebar's right-click "Ajouter aux favoris" / "Retirer des favoris" — the same change a drag onto or out of Favoris makes.</summary>
    [RelayCommand]
    private Task ToggleFavoriteAsync(IChannelListItem item) => SetFavoriteAsync(item.Id, !item.IsFavorite);

    [RelayCommand]
    private async Task ToggleMuteAsync(IChannelListItem item)
    {
        var muted = !item.IsMuted;
        try
        {
            await _service.SetChannelMutedAsync(_session.BaseUrl, _session.Token, _session.User.Id, item.Id, muted);
        }
        catch (MattermostServiceException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        item.IsMuted = muted;
        var dto = _loadedChannels.FirstOrDefault(c => c.Id == item.Id);
        if (dto is not null)
        {
            dto.IsMuted = muted;
        }
        RefreshUnreadAggregates();
    }

    /// <summary>The "Renommer pour moi" box — open while a name is being typed for RenameTarget.</summary>
    [ObservableProperty]
    public partial bool IsRenameChannelOpen { get; set; }

    [ObservableProperty]
    public partial string RenameChannelText { get; set; } = "";

    /// <summary>"Nom d'origine : …" under the box's title, so the real name stays in view while typing a new one.</summary>
    [ObservableProperty]
    public partial string RenameChannelOriginalName { get; set; } = "";

    [ObservableProperty]
    public partial string? RenameChannelError { get; set; }

    private IChannelListItem? _renameTarget;

    /// <summary>Generous for a sidebar row, and far under the 2000 characters the server allows a preference value.</summary>
    public const int MaxChannelAliasLength = 64;

    [RelayCommand]
    private void RequestRenameChannel(IChannelListItem item)
    {
        _renameTarget = item;
        RenameChannelText = item.ShownName;
        RenameChannelOriginalName = item.OriginalName;
        RenameChannelError = null;
        IsRenameChannelOpen = true;
    }

    [RelayCommand]
    private void CancelRenameChannel()
    {
        _renameTarget = null;
        IsRenameChannelOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmRenameChannelAsync()
    {
        if (_renameTarget is not { } item)
        {
            IsRenameChannelOpen = false;
            return;
        }

        // Typing the real name back, or clearing the box, both mean "no name
        // of my own" — stored as nothing rather than as a copy of the
        // original, which would stop following the channel if its owner
        // renamed it on the server.
        var alias = RenameChannelText.Trim();
        if (alias.Length > MaxChannelAliasLength)
        {
            alias = alias[..MaxChannelAliasLength].TrimEnd();
        }
        if (alias == item.OriginalName)
        {
            alias = "";
        }

        if (await SaveChannelAliasAsync(item.Id, alias))
        {
            _renameTarget = null;
            IsRenameChannelOpen = false;
        }
    }

    [RelayCommand]
    private async Task ResetChannelNameAsync(IChannelListItem item)
    {
        await SaveChannelAliasAsync(item.Id, "");
    }

    /// <summary>
    /// Saves to the server first and only then repaints: a name that failed
    /// to save would otherwise show here and quietly vanish on the next
    /// launch. The repaint is the same cheap local rebuild a favorite drag
    /// uses — nothing is re-fetched.
    /// </summary>
    private async Task<bool> SaveChannelAliasAsync(string channelId, string alias)
    {
        try
        {
            await _service.SetChannelAliasAsync(_session.BaseUrl, _session.Token, _session.User.Id, channelId, alias);
        }
        catch (MattermostServiceException ex)
        {
            if (IsRenameChannelOpen)
            {
                RenameChannelError = ex.Message;
            }
            else
            {
                ErrorMessage = ex.Message;
            }
            return false;
        }

        if (alias.Length == 0)
        {
            _channelAliases.TryRemove(channelId, out _);
        }
        else
        {
            _channelAliases[channelId] = alias;
        }

        PopulateChannels(VisibleChannelsSorted(_loadedChannels), _activeChannelId ?? "");
        await PopulateDirectMessagesAsync(_loadedChannels, allowNetwork: false);
        if (_activeChannelId == channelId && _loadedChannels.FirstOrDefault(c => c.Id == channelId) is { } active)
        {
            ShowActiveChannelName(active);
        }
        return true;
    }

    private async Task MarkChannelViewedOnServerAsync(string channelId)
    {
        try
        {
            await _service.MarkChannelViewedAsync(_session.BaseUrl, _session.Token, channelId);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("badges", $"the server refused to mark {channelId} as viewed: {ex.Message}");
            // Best-effort — the badge already cleared locally; a failure here
            // just means it could reappear on the next real fetch, no worse
            // than not having this call at all.
        }
    }

    /// <summary>The name shown everywhere in the app: the one this user gave the channel, when there is one.</summary>
    private string ChannelDisplayName(ChannelDto channel) => AliasOr(channel.Id, ChannelOriginalName(channel));

    /// <summary>The name everyone else sees — the server's, or for a DM the participants' names.</summary>
    private string ChannelOriginalName(ChannelDto channel) =>
        _dmDisplayNames.TryGetValue(channel.Id, out var name) ? name : channel.DisplayName;

    private string AliasOr(string channelId, string originalName) =>
        _channelAliases.TryGetValue(channelId, out var alias) && !string.IsNullOrWhiteSpace(alias) ? alias : originalName;

    /// <summary>Sidebar order follows the name on screen, so a renamed channel sits where its new name says it should.</summary>
    private List<ChannelDto> VisibleChannelsSorted(IEnumerable<ChannelDto> allChannels) =>
        allChannels.Where(c => c.IsPublicOrPrivate)
            .OrderBy(c => AliasOr(c.Id, c.DisplayName))
            .ToList();

    /// <summary>
    /// Mattermost direct-message channels don't carry a useful display_name
    /// of their own — a 1:1 DM channel's `name` is literally
    /// "{userId1}__{userId2}" (sorted), so the other participant's id is
    /// derived from that rather than an extra per-channel members call. A
    /// group DM's `name` isn't parseable this way, so its participant list
    /// comes from a separate `GetChannelMembers` call instead (cache-first,
    /// refreshed over the network when allowed).
    /// </summary>
    /// <summary>Mattermost's own status strings. Anything unrecognised reads as offline.</summary>
    private static PresenceStatus ToPresence(string status) => status switch
    {
        "online" => PresenceStatus.Online,
        "away" => PresenceStatus.Away,
        "dnd" => PresenceStatus.DoNotDisturb,
        _ => PresenceStatus.Offline,
    };

    /// <summary>
    /// Re-asks the server who is online and updates the existing rows in
    /// place. Presence is never cached by the core — it is meaningless once
    /// stale — so it has to be refreshed on a timer; fetching it only at
    /// startup left every contact frozen at whatever they were when the app
    /// opened. Updating in place rather than rebuilding the list keeps this
    /// off the UI's critical path entirely.
    /// </summary>
    private async Task RefreshPresenceAsync()
    {
        // The DM sidebar's contacts *and* everyone whose message is
        // currently loaded: a channel's authors carry the same dot, and a
        // dot that never refreshes is worse than no dot at all. Both sets
        // are small — one conversation's window is a handful of distinct
        // people — and they overlap heavily in a DM, which is exactly what
        // Distinct() is for. Gathered on the UI thread because this runs
        // from the polling loop, and these collections are rebuilt under it.
        // This user is always included: the server changes their status on
        // its own too (away after a while idle, back online), and the picker
        // at the bottom of the sidebar has to follow or it contradicts the
        // dot on their own messages.
        var userIds = await Dispatcher.UIThread.InvokeAsync(() =>
            DirectMessages.Concat(FavoriteDirectMessages)
                .Where(dm => !dm.IsGroup && dm.OtherUserId.Length > 0)
                .Select(dm => dm.OtherUserId)
                .Concat(LoadedMessageAuthorIds())
                .Append(_session.User.Id)
                .Distinct()
                .ToList());

        var askedAt = DateTime.UtcNow;
        List<UserStatusDto> statuses;
        try
        {
            statuses = await _service.GetStatusesAsync(_session.BaseUrl, _session.Token, userIds);
            _presenceReadFailing = false;
        }
        catch (Exception ex)
        {
            // Presence is cosmetic — a failed refresh just leaves the last
            // known values in place until the next attempt. Logged once per
            // run of failures: a status stuck on screen is otherwise
            // impossible to tell apart from one the server really holds.
            if (!_presenceReadFailing)
            {
                _presenceReadFailing = true;
                CrashLogger.Write("presence", $"status read failed, keeping the last known values: {(ex is MattermostServiceException ? ex.Message : ex.GetType().Name)}");
            }
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => ApplyStatuses(statuses, askedAt, live: false));
    }

    /// <summary>
    /// Statuses the server announced over the live connection since the last
    /// tick. Without these the app only learnt of a change at its next
    /// minute's read: back at the keyboard, the picker went on saying "away"
    /// for up to a minute after the server had already put the user back.
    /// </summary>
    private async Task ApplyLiveStatusesAsync(List<UserStatusDto> statuses)
    {
        if (statuses.Count == 0)
        {
            return;
        }
        var receivedAt = DateTime.UtcNow;
        await Dispatcher.UIThread.InvokeAsync(() => ApplyStatuses(statuses, receivedAt - LiveStatusPickGrace, live: true));
    }

    /// <summary>
    /// A live event announcing this user's status within this long after a
    /// pick may have left the server before the pick reached it; the pick
    /// wins.
    /// </summary>
    private static readonly TimeSpan LiveStatusPickGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Writes statuses into the dots and the picker. <paramref name="askedAt"/>:
    /// a pick made after it is newer than these values. A live event covers
    /// anyone on the server, so it only updates people already shown.
    /// </summary>
    /// <summary>The last status read failed; cleared by the next one that works.</summary>
    private bool _presenceReadFailing;

    /// <summary>What <see cref="LogMyStatus"/> last wrote, so that the minute's reads log nothing new.</summary>
    private (PresenceStatus Status, bool Manual, bool ManualUnknown)? _lastLoggedMyStatus;

    /// <summary>
    /// Logs this user's own status whenever it, or whether it counts as
    /// picked by hand, changes — with where the change came from. A status
    /// that stays "away" while the user is at the keyboard can then be told
    /// apart: held by the server as picked by hand, or never re-read.
    /// Nothing but the status words goes in, no user or server names.
    /// </summary>
    private void LogMyStatus(string origin)
    {
        var now = (MyStatus, _myStatusIsManual, _myStatusManualUnknown);
        if (_lastLoggedMyStatus == now)
        {
            return;
        }
        _lastLoggedMyStatus = now;
        var manual = _myStatusManualUnknown ? "picked by hand: not known yet" : _myStatusIsManual ? "picked by hand" : "automatic";
        CrashLogger.Write("presence", $"my status is now {MyStatus} ({manual}), from {origin}");
    }

    private void ApplyStatuses(List<UserStatusDto> statuses, DateTime askedAt, bool live)
    {
        var changed = false;
        foreach (var status in statuses)
        {
            if (status.UserId == _session.User.Id)
            {
                // A pick made while this request was out is newer than
                // its answer — keep the pick.
                if (_lastStatusPickedAt < askedAt)
                {
                    var newStatus = ToPresence(status.Status);
                    // Live events don't say whether a status was picked by
                    // hand; only a read does. A live change leaves it unknown
                    // until the next read, asked for at once: until then
                    // coming back is not acted on, or an "away" picked on
                    // another device showed this user available for a while.
                    if (!live)
                    {
                        _myStatusIsManual = status.Manual;
                        _myStatusManualUnknown = false;
                    }
                    else if (newStatus != MyStatus)
                    {
                        _myStatusManualUnknown = true;
                        _lastPresenceRefreshAt = DateTime.MinValue;
                    }
                    MyStatus = newStatus;
                    LogMyStatus(live ? "live event" : "status read");
                }
                // Written directly as well: MyStatus's change handler
                // doesn't run when the value is unchanged.
                _presenceByUserId[status.UserId] = MyStatus;
                changed = true;
                continue;
            }
            if (live && !_presenceByUserId.ContainsKey(status.UserId))
            {
                continue;
            }
            _presenceByUserId[status.UserId] = ToPresence(status.Status);
            changed = true;
        }
        if (!changed)
        {
            return;
        }

        foreach (var dm in DirectMessages.Concat(FavoriteDirectMessages))
        {
            if (!dm.IsGroup && _presenceByUserId.TryGetValue(dm.OtherUserId, out var presence))
            {
                dm.Presence = presence;
            }
        }
        ApplyPresenceToMessages();
    }

    /// <summary>
    /// Tells the server the user is still here, as long as they've touched
    /// the keyboard or mouse recently. Keeping the socket open isn't enough
    /// for the server — without this it marked the user away after five
    /// minutes while the picker still said available. A hand-picked away or
    /// do-not-disturb is never overridden (see ws.rs).
    /// </summary>
    private async Task ReportActivityAsync(bool isIdle)
    {
        if (isIdle)
        {
            return;
        }
        try
        {
            await _service.SendActiveStatusAsync(true);
        }
        catch
        {
            // Best-effort — the next minute's report tries again.
        }
    }


    /// <summary>Everyone with a message currently loaded — the channel, the open thread and its root.</summary>
    private IEnumerable<string> LoadedMessageAuthorIds()
    {
        var ids = Messages.Concat(ThreadReplies).Select(m => m.AuthorUserId);
        if (ThreadRootMessage is not null)
        {
            ids = ids.Append(ThreadRootMessage.AuthorUserId);
        }
        return ids.Where(id => id.Length > 0);
    }

    /// <summary>
    /// Stamps the presence table onto every loaded message. Cheap enough to
    /// run wholesale: it only assigns, and a message whose presence hasn't
    /// actually changed raises no notification (the property setter compares
    /// first), so nothing repaints needlessly.
    /// </summary>
    private void ApplyPresenceToMessages()
    {
        foreach (var message in Messages)
        {
            ApplyPresence(message);
        }
        foreach (var reply in ThreadReplies)
        {
            ApplyPresence(reply);
        }
        if (ThreadRootMessage is not null)
        {
            ApplyPresence(ThreadRootMessage);
        }
    }

    /// <summary>
    /// Gives one message the author's last known presence, if there is one.
    /// Leaves it null otherwise, which hides the dot — better than a grey
    /// circle claiming someone is offline when nobody has actually asked.
    /// </summary>
    private void ApplyPresence(MessageItem message)
    {
        if (_presenceByUserId.TryGetValue(message.AuthorUserId, out var presence))
        {
            message.Presence = presence;
        }
    }

    /// <summary>
    /// Fills the gap for message authors the presence table has never heard
    /// of — the common case in a channel, where most people posting aren't
    /// in the DM sidebar. Fired off after every repaint, and a repaint
    /// happens on every poll tick, so it has to cost nothing in the usual
    /// case: it asks about each person exactly once and returns without
    /// touching the network as soon as everyone loaded has been asked
    /// about. A person it fails on isn't retried from here — the sixty-
    /// second refresh already covers every loaded author, which makes it
    /// the retry path, and a failing request is usually a connection that's
    /// down anyway.
    /// </summary>
    private async Task EnsurePresenceForLoadedAuthorsAsync()
    {
        var unknown = LoadedMessageAuthorIds()
            .Where(id => !_presenceByUserId.ContainsKey(id) && !_presenceAskedForUserIds.Contains(id))
            .Distinct()
            .ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        // Marked before the await, so a second repaint arriving while this
        // one is still in flight doesn't ask for the same people again.
        foreach (var id in unknown)
        {
            _presenceAskedForUserIds.Add(id);
        }

        List<UserStatusDto> statuses;
        try
        {
            statuses = await _service.GetStatusesAsync(_session.BaseUrl, _session.Token, unknown);
        }
        catch
        {
            // Cosmetic, same as the timed refresh — the dots simply stay
            // hidden for these authors until it comes round again.
            return;
        }

        foreach (var status in statuses)
        {
            _presenceByUserId[status.UserId] = ToPresence(status.Status);
        }

        await Dispatcher.UIThread.InvokeAsync(ApplyPresenceToMessages);
    }

    private async Task PopulateDirectMessagesAsync(List<ChannelDto> allChannels, bool allowNetwork)
    {
        // Mattermost creates the DM/GM channel record the moment a
        // conversation is opened, before any message is actually sent —
        // total_msg_count is what tells an unused one apart from a real one.
        // Most recent activity first, like every real chat client.
        var dmChannels = allChannels
            .Where(c => (c.Type == "D" || c.Type == "G") && c.TotalMsgCount > 0)
            .OrderByDescending(c => c.LastPostAt)
            .ToList();
        if (dmChannels.Count == 0)
        {
            DirectMessages.Clear();
            FavoriteDirectMessages.Clear();
            OnPropertyChanged(nameof(HasFavorites));
            return;
        }

        var otherUserIdByChannel = new Dictionary<string, string>();
        var participantIdsByChannel = new Dictionary<string, List<string>>();
        foreach (var c in dmChannels)
        {
            if (c.Type == "D")
            {
                var parts = c.Name.Split("__");
                if (parts.Length != 2)
                {
                    continue;
                }
                otherUserIdByChannel[c.Id] = parts[0] == _session.User.Id ? parts[1] : parts[0];
            }
            else
            {
                List<string> memberIds;
                if (allowNetwork)
                {
                    try
                    {
                        memberIds = await _service.GetChannelMembersAsync(_session.BaseUrl, _session.Token, c.Id);
                    }
                    catch
                    {
                        memberIds = await _service.GetCachedChannelMembersAsync(c.Id);
                    }
                }
                else
                {
                    memberIds = await _service.GetCachedChannelMembersAsync(c.Id);
                }
                participantIdsByChannel[c.Id] = memberIds.Where(id => id != _session.User.Id).ToList();
            }
        }

        var otherUserIds = otherUserIdByChannel.Values
            .Concat(participantIdsByChannel.Values.SelectMany(ids => ids))
            .Distinct()
            .ToList();
        var users = (await _service.GetCachedUsersAsync(otherUserIds)).ToDictionary(u => u.Id);

        if (allowNetwork)
        {
            var missing = otherUserIds.Where(id => !users.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, missing))
                {
                    users[user.Id] = user;
                }
            }
        }

        var statuses = new Dictionary<string, string>();
        if (allowNetwork)
        {
            try
            {
                statuses = (await _service.GetStatusesAsync(_session.BaseUrl, _session.Token, otherUserIds))
                    .ToDictionary(s => s.UserId, s => s.Status);
                foreach (var (userId, status) in statuses)
                {
                    _presenceByUserId[userId] = ToPresence(status);
                }
            }
            catch
            {
                // Presence is a nice-to-have; don't let it block the DM list itself.
            }
        }

        _dmDisplayNames.Clear();
        var items = new List<DirectMessageItem>();
        foreach (var c in dmChannels)
        {
            var unreadCount = Math.Max(0, c.TotalMsgCount - c.MsgCount);

            if (c.Type == "G")
            {
                if (!participantIdsByChannel.TryGetValue(c.Id, out var participantIds) || participantIds.Count == 0)
                {
                    continue;
                }
                var participantNames = participantIds
                    .Select(id => users.TryGetValue(id, out var u) ? u.DisplayName : Loc.S.UnknownUser)
                    .OrderBy(name => name)
                    .ToList();
                var displayName = string.Join(", ", participantNames);
                _dmDisplayNames[c.Id] = displayName;

                items.Add(new DirectMessageItem
                {
                    Id = c.Id,
                    DisplayName = AliasOr(c.Id, displayName),
                    OriginalName = displayName,
                    ShowOriginalNameTip = Settings.ShowOriginalNameTips,
                    Initials = "",
                    AvatarHex = AvatarColorFor(c.Id),
                    Presence = PresenceStatus.Offline,
                    IsGroup = true,
                    IsSelected = c.Id == _activeChannelId,
                    IsFavorite = _favoriteChannelIds.Contains(c.Id),
                    IsMuted = c.IsMuted,
                    HasUnread = unreadCount > 0,
                    MentionCount = (int)c.MentionCount,
                });
                continue;
            }

            if (!otherUserIdByChannel.TryGetValue(c.Id, out var otherId))
            {
                continue;
            }
            users.TryGetValue(otherId, out var user);
            var otherDisplayName = user?.DisplayName ?? Loc.S.UnknownUser;
            _dmDisplayNames[c.Id] = otherDisplayName;

            // Falls back to what was last known rather than to Offline: a
            // rebuild that couldn't reach the network knows nothing new, and
            // "nothing new" is not the same as "everyone left".
            var presence = _presenceByUserId.TryGetValue(otherId, out var known)
                ? known
                : PresenceStatus.Offline;

            var dmItem = new DirectMessageItem
            {
                Id = c.Id,
                DisplayName = AliasOr(c.Id, otherDisplayName),
                OriginalName = otherDisplayName,
                ShowOriginalNameTip = Settings.ShowOriginalNameTips,
                Initials = user?.Initials ?? "?",
                AvatarHex = AvatarColorFor(otherId),
                OtherUserId = otherId,
                Presence = presence,
                IsSelected = c.Id == _activeChannelId,
                IsFavorite = _favoriteChannelIds.Contains(c.Id),
                IsMuted = c.IsMuted,
                HasUnread = unreadCount > 0,
                MentionCount = (int)c.MentionCount,
            };
            _ = ResolveDirectMessageAvatarAsync(dmItem, otherId);
            items.Add(dmItem);
        }

        // `items` is already in dmChannels' order (most recent activity first).
        DirectMessages.Clear();
        var favorites = new List<DirectMessageItem>();
        foreach (var item in items)
        {
            if (item.IsFavorite)
            {
                favorites.Add(item);
            }
            else
            {
                DirectMessages.Add(item);
            }
        }

        FavoriteDirectMessages.Clear();
        foreach (var item in OrderByFavoritePosition(favorites))
        {
            FavoriteDirectMessages.Add(item);
        }
        OnPropertyChanged(nameof(HasFavorites));
        RefreshUnreadAggregates();
    }

    /// <summary>"Less than two minutes" per an explicit request — the same window every grouping site below uses.</summary>
    private const long ContinuationWindowMillis = 2 * 60 * 1000;

    /// <summary>True when a message immediately follows one from the same author less than two minutes ago — the header (avatar/name) is skipped for it, official-client style.</summary>
    private static bool IsContinuationOf(MessageItem? previous, string authorUserId, long createAtMillis) =>
        previous is not null
        && previous.AuthorUserId == authorUserId
        && createAtMillis - previous.CreateAtMillis < ContinuationWindowMillis;

    /// <summary>
    /// The date label to draw above a message, or null when it falls on the
    /// same local day as the one before it. A list's first message always
    /// gets one, so a conversation opens stating what day the reader is
    /// looking at instead of showing bare "14:32" stamps.
    /// </summary>
    private static string? DateSeparatorFor(long? previousCreateAtMillis, long createAtMillis)
    {
        var day = LocalDayOf(createAtMillis);
        if (previousCreateAtMillis is { } before && LocalDayOf(before) == day)
        {
            return null;
        }
        return FormatDateSeparator(day);
    }

    private static DateTime LocalDayOf(long createAtMillis) =>
        DateTimeOffset.FromUnixTimeMilliseconds(createAtMillis).ToLocalTime().Date;

    /// <summary>
    /// Spelled out in the interface language, whatever the machine's locale
    /// is, rather than following CurrentCulture and landing a line in another
    /// language in the middle of the conversation. The year is dropped for the current year, which
    /// is where nearly all reading happens.
    /// </summary>
    private static string FormatDateSeparator(DateTime day)
    {
        var today = DateTime.Today;
        if (day == today)
        {
            return Loc.S.Today;
        }
        if (day == today.AddDays(-1))
        {
            return Loc.S.Yesterday;
        }

        var format = day.Year == today.Year ? Loc.S.DaySeparatorFormat : Loc.S.DaySeparatorFormatWithYear;
        var label = day.ToString(format, Loc.Culture);
        return char.ToUpper(label[0], Loc.Culture) + label[1..];
    }

    /// <summary>The day the separators on screen were worded for — compared on every poll tick so a session left open overnight re-words them (see StartPollingLoop).</summary>
    private DateTime _dateSeparatorDay = DateTime.Today;

    private void RefreshDateSeparatorLabels()
    {
        _dateSeparatorDay = DateTime.Today;

        static void Relabel(MessageItem message)
        {
            if (message.HasDateSeparator)
            {
                message.DateSeparatorLabel = FormatDateSeparator(LocalDayOf(message.CreateAtMillis));
            }
        }

        foreach (var message in Messages.Concat(ThreadReplies))
        {
            Relabel(message);
        }
        if (ThreadRootMessage is { } root)
        {
            Relabel(root);
        }
    }

    /// <summary>
    /// How many of the oldest messages may have left the top of the list
    /// while everything after them is kept in place. The cache trims a
    /// channel to its history limit when the channel is opened, which drops
    /// a few of its oldest messages; more than this is not a trim but a
    /// different window of the conversation, and is rebuilt.
    /// </summary>
    private const int MaxDroppedHeadMessages = 100;

    /// <returns>True when the list was rebuilt from scratch — the caller then has its own scrolling to do.</returns>
    private bool PopulateMessages(List<PostDto> posts, Dictionary<string, UserDto> authors)
    {
        // Thread replies are shown inline too (not just in the thread panel)
        // so nothing gets missed just by not having a thread open — marked
        // with an accent bar so their thread membership is still visible.
        var ordered = posts.OrderBy(p => p.CreateAt).ToList();
        // For resolving a reply's quoted-root preview below — only from
        // what's already in this same batch (see QuotedAuthorName's doc
        // comment for why this is never resolved later/asynchronously).
        var postsById = ordered.ToDictionary(p => p.Id);

        var keys = ordered.Select(RenderKey).ToList();

        // Pending bubbles always sit at the end and are re-appended by the
        // caller straight after, so drop them before reconciling the real
        // ones — otherwise they'd break the prefix comparison below.
        while (Messages.Count > 0 && Messages[^1].IsPending)
        {
            Messages.RemoveAt(Messages.Count - 1);
        }

        // Older messages loaded above what is shown (scrolling up past the
        // top): the new list holds them, then exactly what is on screen.
        // They are inserted at the top and the rest left where it is; the
        // reading position keeper holds the view on the message the reader
        // was looking at. Rebuilt instead, the list would jump back to its
        // start or end.
        if (Messages.Count == _lastRenderedPostKeys.Count && Messages.Count > 0 && keys.Count > Messages.Count)
        {
            var shownIds = _lastRenderedPostKeys.Select(PostIdOfKey).ToList();
            var addedHead = keys.FindIndex(key => PostIdOfKey(key) == shownIds[0]);
            if (addedHead > 0
                && keys.Count >= addedHead + shownIds.Count
                && keys.Skip(addedHead).Take(shownIds.Count).Select(PostIdOfKey).SequenceEqual(shownIds))
            {
                MessageRowsChanging?.Invoke(this, EventArgs.Empty);
                MessageItem? above = null;
                for (var i = 0; i < addedHead; i++)
                {
                    above = BuildMessageItem(ordered[i], above, postsById, authors);
                    Messages.Insert(i, above);
                }
                // The message that opened the list now follows another: its
                // day may be that one's, and it may continue that author's.
                var formerFirst = Messages[addedHead];
                formerFirst.DateSeparatorLabel = DateSeparatorFor(above!.CreateAtMillis, formerFirst.CreateAtMillis);
                formerFirst.IsContinuation = IsContinuationOf(above, formerFirst.AuthorUserId, formerFirst.CreateAtMillis);
                // As if these had always been on screen: what follows
                // compares, updates and appends as usual.
                _lastRenderedPostKeys = keys.Take(addedHead).Concat(_lastRenderedPostKeys).ToList();
            }
        }

        // The overwhelmingly common update is "one more message arrived":
        // everything already on screen is still there, unchanged, in the
        // same order. Rebuilding the whole list for that discarded and
        // recreated every MessageItem (455 of them on a busy channel), fired
        // an avatar lookup per message, and made the virtualizing panel tear
        // down and re-realize its rows — visible as a hitch mid-read. When
        // the new list starts with exactly what's already shown, append the
        // tail instead and leave the rest untouched.
        // Matched on message id alone, not on the whole key: an edited
        // message keeps its place in the list, so it should be updated where
        // it sits rather than forcing everything to be rebuilt around it.
        // The oldest few may also have gone from the top (the cache trimming
        // the channel to its history limit): what follows them is still kept.
        // Without this, opening a channel at the limit rebuilt the whole list
        // and the view jumped.
        var keptCount = 0;
        var droppedHead = 0;
        if (Messages.Count == _lastRenderedPostKeys.Count && Messages.Count > 0 && keys.Count > 0)
        {
            var shownIds = _lastRenderedPostKeys.Select(PostIdOfKey).ToList();
            droppedHead = shownIds.IndexOf(PostIdOfKey(keys[0]));
            var remaining = shownIds.Count - droppedHead;
            if (droppedHead >= 0
                && droppedHead <= MaxDroppedHeadMessages
                && keys.Count >= remaining
                && shownIds.Skip(droppedHead).SequenceEqual(keys.Take(remaining).Select(PostIdOfKey)))
            {
                keptCount = remaining;
            }
        }

        if (keptCount > 0)
        {
            var announced = false;
            var previousKeys = _lastRenderedPostKeys;
            if (droppedHead > 0)
            {
                // Rows leaving above the view shift everything under them;
                // the reading position keeper puts the view back.
                MessageRowsChanging?.Invoke(this, EventArgs.Empty);
                announced = true;
                for (var i = 0; i < droppedHead; i++)
                {
                    Messages.RemoveAt(0);
                }
                previousKeys = previousKeys.Skip(droppedHead).ToList();
                // The new first message opens the list, so it states its day.
                Messages[0].DateSeparatorLabel = DateSeparatorFor(null, Messages[0].CreateAtMillis);
            }

            // Same id, something else about it moved. Text and reactions are
            // compared separately so a reaction never forces the text to be
            // reset (which would throw away the parsed-and-cached line split
            // for nothing), and neither forces a rebuild of the list.
            for (var i = 0; i < keptCount; i++)
            {
                if (previousKeys[i] == keys[i])
                {
                    continue;
                }

                // Someone else's reaction, edit or pin on a message already
                // on screen — announced once per batch, before the first change.
                if (!announced)
                {
                    MessageRowsChanging?.Invoke(this, EventArgs.Empty);
                    announced = true;
                }

                if (EditPartOfKey(previousKeys[i]) != EditPartOfKey(keys[i]))
                {
                    Messages[i].ApplyEditedText(ordered[i].Message);
                }
                if (ReactionPartOfKey(previousKeys[i]) != ReactionPartOfKey(keys[i]))
                {
                    ReplaceReactionsInPlace(Messages[i], ordered[i]);
                }
                if (PinnedPartOfKey(previousKeys[i]) != PinnedPartOfKey(keys[i]))
                {
                    Messages[i].IsPinned = ordered[i].IsPinned;
                }
            }

            // A thread that gained replies: someone answered a message already
            // on screen, and its "N réponses" has to follow. Judged here rather
            // than through the render key, and only ever upwards: the count the
            // network gives and the count the cache derives (from the replies it
            // happens to hold) can differ, and letting them overwrite one another
            // would make the figure flip each time the list is repainted from
            // the other source.
            for (var i = 0; i < keptCount; i++)
            {
                var replies = (int)ordered[i].ReplyCount;
                if (replies > Messages[i].ThreadReplyCount)
                {
                    if (!announced)
                    {
                        MessageRowsChanging?.Invoke(this, EventArgs.Empty);
                        announced = true;
                    }
                    Messages[i].ThreadReplyCount = replies;
                }
            }
        }
        else
        {
            Messages.Clear();
        }

        _lastRenderedPostKeys = keys;

        var appended = false;
        MessageItem? previous = Messages.Count > 0 ? Messages[^1] : null;
        foreach (var post in ordered.Skip(keptCount))
        {
            appended = true;
            var item = BuildMessageItem(post, previous, postsById, authors);
            Messages.Add(item);
            previous = item;
        }

        UpdateChannelStartCard(announce: keptCount > 0);

        // Anyone here the presence table has never seen — a channel's
        // authors mostly aren't in the DM sidebar — is looked up in the
        // background, so the dots fill in without holding up the repaint.
        _ = EnsurePresenceForLoadedAuthorsAsync();

        // Only an append onto an existing list is "new traffic arriving".
        // A from-scratch repaint (channel switch, jump to a search result)
        // has its own scrolling to do and must not be overridden.
        if (appended && keptCount > 0)
        {
            MessagesAppended?.Invoke(this, EventArgs.Empty);
        }
        return keptCount == 0;
    }

    /// <summary>
    /// One row of the channel list, for `post` shown right after `previous`
    /// (null at the top). Starts the avatar lookup on its way out.
    /// </summary>
    private MessageItem BuildMessageItem(PostDto post, MessageItem? previous, Dictionary<string, PostDto> postsById, Dictionary<string, UserDto> authors)
    {
        authors.TryGetValue(post.UserId, out var author);

        // A burst of replies to the same message only quotes it once: a
        // reply that follows the same author's previous reply in that
        // thread by under two minutes reads as a plain continuation. It
        // still belongs to the thread (ThreadRootId below), so "Répondre"
        // keeps opening it.
        var continuesSameThread = !string.IsNullOrEmpty(post.RootId)
            && previous?.ThreadRootId == post.RootId
            && IsContinuationOf(previous, post.UserId, post.CreateAt);

        string? quotedAuthorName = null;
        string? quotedText = null;
        if (!string.IsNullOrEmpty(post.RootId) && !continuesSameThread && postsById.TryGetValue(post.RootId, out var rootPost))
        {
            authors.TryGetValue(rootPost.UserId, out var rootAuthor);
            quotedAuthorName = rootAuthor?.DisplayName ?? Loc.S.UnknownUser;
            quotedText = TruncateQuote(rootPost.Message);
        }

        var item = new MessageItem
        {
            Id = post.Id,
            AuthorUserId = post.UserId,
            AuthorName = author?.DisplayName ?? Loc.S.UnknownUser,
            AuthorInitials = author?.Initials ?? "?",
            AvatarHex = AvatarColorFor(post.UserId),
            TimeLabel = FormatTime(post.CreateAt),
            CreateAtMillis = post.CreateAt,
            Text = post.Message,
            IsMine = post.UserId == _session.User.Id,
            MentionsMe = post.UserId != _session.User.Id && MentionTextHelper.MentionsUser(post.Message, _session.User.Username),
            IsEdited = post.EditAt > 0,
            ThreadReplyCount = (int)post.ReplyCount,
            ThreadRootId = string.IsNullOrEmpty(post.RootId) ? null : post.RootId,
            QuotedAuthorName = quotedAuthorName,
            QuotedText = quotedText,
            LinkPreview = BuildLinkPreview(post),
            IsLinkPreviewCollapsed = _collapsedLinkPreviewPosts.Contains(post.Id),
            LinkedMessage = BuildLinkedMessage(post, authors),
            IsContinuation = IsContinuationOf(previous, post.UserId, post.CreateAt),
            DateSeparatorLabel = DateSeparatorFor(previous?.CreateAtMillis, post.CreateAt),
            Reactions = BuildReactions(post),
            Attachments = BuildAttachments(post),
            LinkedPictures = BuildLinkedPictures(post),
            ShowsLinkedPictures = Settings.ShowLinkPreviews,
            AreImagesCollapsed = _collapsedImagePosts.Contains(post.Id),
            IsPinned = post.IsPinned,
            EmojiImageResolver = ResolveTextEmojiAsync,
        };
        _ = ResolveMessageAvatarAsync(item, post.UserId);
        ApplyPresence(item);
        return item;
    }

    /// <summary>
    /// Everything about a message that the view renders and that can change
    /// under it without the message itself being replaced: its edit stamp,
    /// its reactions and whether it's pinned. Compared field by field so
    /// each change updates only what it affects. The separator is a control
    /// character precisely because no id, emoji name or user id can contain
    /// one.
    /// </summary>
    private static string RenderKey(PostDto post)
    {
        var reactions = string.Join(
            ",",
            post.Metadata.Reactions
                .Select(r => $"{r.EmojiName}={r.UserId}")
                .OrderBy(r => r, StringComparer.Ordinal));
        return string.Join(KeySeparator, post.Id, post.EditAt, reactions, post.IsPinned ? 1 : 0);
    }

    /// <summary>The character the parts of a render key are joined with (a control character, which no id, emoji name or user id can hold).</summary>
    private const char KeySeparator = '\u0001';

    private static string PostIdOfKey(string key) => PartOfKey(key, 0);
    private static string EditPartOfKey(string key) => PartOfKey(key, 1);
    private static string ReactionPartOfKey(string key) => PartOfKey(key, 2);
    private static string PinnedPartOfKey(string key) => PartOfKey(key, 3);

    private static string PartOfKey(string key, int index)
    {
        var parts = key.Split(KeySeparator);
        return index < parts.Length ? parts[index] : "";
    }

    /// <summary>
    /// Swaps a message's reaction pills for a fresh set without touching
    /// anything else about the row — what makes someone else's reaction
    /// appear live instead of on the next channel switch.
    /// </summary>
    private void ReplaceReactionsInPlace(MessageItem item, PostDto post)
    {
        var fresh = BuildReactions(post);
        item.Reactions.Clear();
        foreach (var reaction in fresh)
        {
            item.Reactions.Add(reaction);
        }
        item.NotifyReactionsChanged();
    }

    /// <summary>Paints the confirmed posts, then appends any still-queued outbox messages for this channel so a pending send doesn't vanish until it's actually flushed.</summary>
    /// <returns>True when the list was rebuilt from scratch rather than updated where it stood.</returns>
    private async Task<bool> PopulateMessagesWithOutboxAsync(string channelId, List<PostDto> posts, Dictionary<string, UserDto> authors, List<OutboxItemDto>? prefetchedOutbox = null)
    {
        await AddLinkedMessageAuthorsAsync(posts, authors);
        if (channelId != _activeChannelId)
        {
            return false;
        }
        var rebuilt = PopulateMessages(posts, authors);
        await AppendPendingOutboxAsync(Messages, channelId, rootId: null, prefetchedOutbox);
        _lastRenderedOutboxIds = Messages.Where(m => m.IsPending).Select(m => m.Id).ToList();
        return rebuilt;
    }

    /// <summary>
    /// The page the server just returned only holds a channel's latest
    /// messages, while the cache — which that page has just been written
    /// into — holds its longer history too. Painting the page on its own
    /// swapped the conversation the cache had just painted for a much
    /// shorter one, rebuilt the list from scratch, and the next poll swapped
    /// the long one back: the view jumped twice on every channel with more
    /// history than one page. This hands back the cache's view instead,
    /// with the authors of its older messages added, or the page itself if
    /// the cache doesn't hold it (a failed write).
    /// </summary>
    /// <summary>Channels known to show their very first message (see IsHistoryCompleteAsync).</summary>
    private readonly HashSet<string> _channelsAtStart = [];

    /// <summary>The message carrying the "start of the channel" card, if any.</summary>
    private MessageItem? _channelStartHolder;

    /// <summary>While the page before the oldest message shown is being fetched: a small pill at the top says so.</summary>
    [ObservableProperty]
    public partial bool IsLoadingOlderMessages { get; set; }

    /// <summary>When fetching older messages last failed: offline, the next scroll waits a little before asking again.</summary>
    private DateTime _olderMessagesFailedAt = DateTime.MinValue;

    private static readonly TimeSpan OlderMessagesRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Scrolled up near the top of the channel: fetches the page of messages
    /// before the oldest one shown and adds it above, the view staying on
    /// the message being read (see PopulateMessages). Called by the window
    /// as the reader scrolls; does nothing while a fetch is under way, once
    /// the channel's first message is shown, or while a search result's
    /// window is displayed instead of the channel.
    /// </summary>
    public async Task LoadOlderMessagesAsync()
    {
        if (_activeChannelId is not { } channelId
            || IsLoadingOlderMessages
            || IsViewingJumpedMessage
            || Messages.Count == 0
            || _channelsAtStart.Contains(channelId)
            || DateTime.UtcNow - _olderMessagesFailedAt < OlderMessagesRetryDelay)
        {
            return;
        }

        IsLoadingOlderMessages = true;
        try
        {
            var (older, atStart) = await _service.GetOlderPostsAsync(_session.BaseUrl, _session.Token, channelId);
            if (atStart)
            {
                _channelsAtStart.Add(channelId);
            }
            if (older.Count > 0)
            {
                // Authors first, so the rows are built with their names.
                var authorIds = older.Select(p => p.UserId).Distinct().ToList();
                await _service.GetUsersAsync(_session.BaseUrl, _session.Token, authorIds);
            }
            if (channelId != _activeChannelId || IsViewingJumpedMessage)
            {
                return;
            }

            var posts = await _service.GetCachedPostsAsync(channelId);
            var authors = (await _service.GetCachedUsersAsync(posts.Select(p => p.UserId).Distinct().ToList())).ToDictionary(u => u.Id);
            await PopulateMessagesWithOutboxAsync(channelId, posts, authors);
        }
        catch (Exception ex)
        {
            // Offline, most likely: the next scroll up tries again.
            _olderMessagesFailedAt = DateTime.UtcNow;
            CrashLogger.Write("load older messages", ex.Message);
        }
        finally
        {
            IsLoadingOlderMessages = false;
        }
    }

    /// <summary>
    /// Asks the core whether the channel shows its very first message, after
    /// a fetch that may have changed it, and puts up or takes down the card.
    /// </summary>
    private async Task RefreshChannelStartAsync(string channelId)
    {
        try
        {
            var complete = await _service.IsHistoryCompleteAsync(channelId);
            var changed = complete ? _channelsAtStart.Add(channelId) : _channelsAtStart.Remove(channelId);
            if (changed && channelId == _activeChannelId)
            {
                UpdateChannelStartCard();
            }
        }
        catch
        {
            // A cache read failing here only leaves the card as it was.
        }
    }

    /// <summary>
    /// Puts the "start of the channel" card on the first message when the
    /// channel's very first message is shown, and takes it off any other.
    /// </summary>
    private void UpdateChannelStartCard(bool announce = true)
    {
        var first = Messages.Count > 0 && !Messages[0].IsPending ? Messages[0] : null;
        var holder = !IsViewingJumpedMessage && _activeChannelId is { } channelId && _channelsAtStart.Contains(channelId) ? first : null;
        if (holder == _channelStartHolder && (holder is null || holder.HasChannelStart))
        {
            return;
        }

        // The card changes a row's height: hold the view where it is — unless
        // the list was just rebuilt, which does its own scrolling.
        if (announce)
        {
            MessageRowsChanging?.Invoke(this, EventArgs.Empty);
        }
        if (_channelStartHolder is not null && _channelStartHolder != holder)
        {
            _channelStartHolder.ChannelStartTitle = null;
        }
        if (holder is not null)
        {
            var isConversation = _loadedChannels.FirstOrDefault(c => c.Id == _activeChannelId)?.Type is "D" or "G";
            holder.ChannelStartText = isConversation ? Loc.S.ChannelStartConversation : Loc.S.ChannelStartChannel;
            holder.ChannelStartTitle = ActiveChannelName;
        }
        _channelStartHolder = holder;
    }

    private async Task<List<PostDto>> WithCachedHistoryAsync(string channelId, List<PostDto> page, Dictionary<string, UserDto> authors)
    {
        try
        {
            var cached = await _service.GetCachedPostsAsync(channelId);
            var cachedIds = cached.Select(p => p.Id).ToHashSet();
            if (!page.All(p => cachedIds.Contains(p.Id)))
            {
                return page;
            }
            var missing = cached.Select(p => p.UserId).Where(id => !authors.ContainsKey(id)).Distinct().ToList();
            if (missing.Count > 0)
            {
                foreach (var user in await _service.GetCachedUsersAsync(missing))
                {
                    authors[user.Id] = user;
                }
            }
            return cached;
        }
        catch
        {
            return page;
        }
    }

    /// <summary>
    /// Adds the authors of linked messages (see BuildLinkedMessage) that
    /// aren't already in `authors` — the original may come from a channel
    /// whose people this one never shows. The cache almost always has them;
    /// the server is asked only for the rest. Costs nothing, and doesn't
    /// even yield, when no message in the batch links to another.
    /// </summary>
    private async Task AddLinkedMessageAuthorsAsync(List<PostDto> posts, Dictionary<string, UserDto> authors)
    {
        var missing = posts
            .SelectMany(p => p.Metadata.Embeds)
            .Where(e => e.Type == "permalink" && e.Data?.Post is not null)
            .Select(e => e.Data!.Post!.UserId)
            .Where(id => id.Length > 0 && !authors.ContainsKey(id))
            .Distinct()
            .ToList();
        if (missing.Count == 0)
        {
            return;
        }
        try
        {
            foreach (var user in await _service.GetCachedUsersAsync(missing))
            {
                authors[user.Id] = user;
            }
            missing.RemoveAll(authors.ContainsKey);
            if (missing.Count > 0)
            {
                foreach (var user in await _service.GetUsersAsync(_session.BaseUrl, _session.Token, missing))
                {
                    authors[user.Id] = user;
                }
            }
        }
        catch (MattermostServiceException)
        {
            // Offline: the card shows "unknown user" rather than holding up the repaint.
        }
    }

    /// <summary>
    /// The card for a message that links to another one, from the preview
    /// the server attached to it — null when there's no such link, or the
    /// server left the preview out (previews turned off, or the original is
    /// somewhere this user can't read). The link itself stays clickable
    /// either way.
    /// </summary>
    private LinkedMessageItem? BuildLinkedMessage(PostDto post, Dictionary<string, UserDto> authors)
    {
        var embed = post.Metadata.Embeds.FirstOrDefault(e => e.Type == "permalink" && e.Data?.Post is not null);
        if (embed?.Data is not { Post: { } linked } data)
        {
            return null;
        }
        authors.TryGetValue(linked.UserId, out var author);
        var channel = _loadedChannels.FirstOrDefault(c => c.Id == data.ChannelId);
        return new LinkedMessageItem
        {
            PostId = linked.Id,
            ChannelId = data.ChannelId,
            AuthorName = author?.DisplayName ?? Loc.S.UnknownUser,
            ChannelLabel = channel is not null ? ChannelDisplayName(channel)
                : data.ChannelDisplayName.Length > 0 ? data.ChannelDisplayName
                : Loc.S.UnknownChannel,
            TimeLabel = FormatSearchResultTime(linked.CreateAt),
            Text = TruncateQuote(linked.Message),
        };
    }

    /// <summary>Appends queued-but-not-yet-sent outbox messages (oldest first) to an already-painted message list, as pending bubbles. Pass a prefetchedOutbox when the caller already has it, to avoid a redundant round trip.</summary>
    private async Task AppendPendingOutboxAsync(ObservableCollection<MessageItem> target, string channelId, string? rootId, List<OutboxItemDto>? prefetchedOutbox = null)
    {
        List<OutboxItemDto> outbox;
        if (prefetchedOutbox is not null)
        {
            outbox = prefetchedOutbox;
        }
        else
        {
            try
            {
                outbox = await _service.GetCachedOutboxAsync();
            }
            catch
            {
                return;
            }
        }

        foreach (var item in outbox
            .Where(o => o.ChannelId == channelId && o.RootId == rootId)
            .OrderBy(o => o.CreatedAt))
        {
            var previous = target.Count > 0 ? target[^1] : null;
            target.Add(ToPendingMessageItem(item, previous));
        }
    }

    private MessageItem ToPendingMessageItem(OutboxItemDto item, MessageItem? previous) => new()
    {
        Id = item.LocalId,
        AuthorUserId = _session.User.Id,
        AuthorName = _session.User.DisplayName,
        AuthorInitials = _session.User.Initials,
        AvatarHex = AvatarColorFor(_session.User.Id),
        TimeLabel = FormatTime(item.CreatedAt),
        CreateAtMillis = item.CreatedAt,
        Text = item.Message,
        IsMine = true,
        IsPending = true,
        IsContinuation = IsContinuationOf(previous, _session.User.Id, item.CreatedAt),
        DateSeparatorLabel = DateSeparatorFor(previous?.CreateAtMillis, item.CreatedAt),
        // A message of one's own, queued or in flight, still shows one's own dot.
        Presence = MyStatus,
    };

    private ObservableCollection<ReactionItem> BuildReactions(PostDto post)
    {
        var items = post.Metadata.Reactions
            .GroupBy(r => r.EmojiName)
            .Select(g => new ReactionItem
            {
                PostId = post.Id,
                EmojiName = g.Key,
                Emoji = EmojiShortcodes.ToGlyph(g.Key),
                Count = g.Count(),
                ReactedByMe = g.Any(r => r.UserId == _session.User.Id),
                UserIds = g.Select(r => r.UserId).Distinct().ToList(),
            })
            .ToList();
        foreach (var reaction in items)
        {
            _ = ResolveReactionImageAsync(reaction);
        }
        return new ObservableCollection<ReactionItem>(items);
    }

    // Mattermost makes no preview of an animated GIF (its web app shows the
    // file itself), yet still reports its dimensions: such a GIF is a
    // picture all the same, its thumbnail taken from the file itself.
    private static bool HasKnownSize(FileDto f) => (f.HasPreviewImage || IsGifName(f.Name)) && f.Width > 0 && f.Height > 0;

    private static bool IsGifName(string name) => Path.GetExtension(name).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    // A message cached before picture dimensions were kept comes back
    // without them, and stays that way until the server is asked for it
    // again — which, for anything older than the latest page of a
    // conversation, is never. Its file name is then all there is to go
    // on: a picture by its extension gets a tile of a fixed shape.
    private static bool IsImage(FileDto f) => HasKnownSize(f)
        || (f.Width == 0 && f.Height == 0 && !f.HasPreviewImage
            && Path.GetExtension(f.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp");

    private ObservableCollection<AttachmentItem> BuildAttachments(PostDto post)
    {
        // A picture on its own gets room to be looked at; several are tiles,
        // so that five photos don't push the conversation off the screen.
        // Linked pictures count: a photo and a GIF are two tiles.
        var alone = post.Metadata.Files.Count(IsImage) + LinkedPictureEmbeds(post).Count == 1;
        var items = post.Metadata.Files.Select(f =>
        {
            var isImage = IsImage(f);
            var (width, height) = !isImage ? (0, 0)
                : HasKnownSize(f) ? ThumbnailBoxFor(f.Width, f.Height, alone)
                : (TileThumbnailMaxWidth, TileThumbnailMaxHeight);
            return new AttachmentItem
            {
                Id = f.Id,
                FileName = f.Name,
                SizeBytes = f.Size,
                IsImage = isImage,
                IsGif = isImage && !_unplayableGifs.ContainsKey(f.Id) && IsGifName(f.Name),
                // A GIF the server made no preview of — an animated one, or
                // one cached without that detail — is read from the file itself.
                ThumbnailFromOriginal = isImage && !f.HasPreviewImage && IsGifName(f.Name),
                ThumbnailWidth = width,
                ThumbnailHeight = height,
                // Not fetched here: the thumbnail asks the first time it's
                // actually shown (see AttachmentItem.Thumbnail).
                ThumbnailResolver = isImage ? ResolvePictureThumbnailAsync : null,
            };
        });
        return new ObservableCollection<AttachmentItem>(items);
    }

    /// <summary>How many linked pictures one message shows; the rest stay plain links in the text.</summary>
    private const int MaxLinkedPicturesShown = 4;

    /// <summary>
    /// The pictures a message's text links to, as the core hands them over
    /// (see PostMetadata in models.rs): a bare picture address is an "image"
    /// embed, a Markdown picture a "markdown_image" one. A Markdown one is
    /// only kept while its address is still in the text — an edit that
    /// removed it must remove the picture too.
    /// </summary>
    private static List<EmbedDto> LinkedPictureEmbeds(PostDto post) => post.Metadata.Embeds
        .Where(e => e.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || e.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        .Where(e => e.Type == "image" || (e.Type == "markdown_image" && post.Message.Contains(e.Url, StringComparison.Ordinal)))
        .DistinctBy(e => e.Url)
        .Take(MaxLinkedPicturesShown)
        .ToList();

    private List<LinkedPictureItem> BuildLinkedPictures(PostDto post)
    {
        var embeds = LinkedPictureEmbeds(post);
        if (embeds.Count == 0)
        {
            return [];
        }
        var alone = post.Metadata.Files.Count(IsImage) + embeds.Count == 1;
        return embeds.Select(e =>
        {
            var image = e.Image;
            var (width, height) = image is { Width: > 0, Height: > 0 }
                ? ThumbnailBoxFor(image.Width, image.Height, alone)
                : (TileThumbnailMaxWidth, TileThumbnailMaxHeight);
            // The server read the format and frame count from the file itself;
            // only a picture cached before those were kept falls back to its address.
            var isGif = image is not null
                ? image.Format.Equals("gif", StringComparison.OrdinalIgnoreCase) && image.FrameCount > 1
                : LinkedPictureFileName(e.Url).EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            return new LinkedPictureItem
            {
                Url = e.Url,
                Name = MarkdownAltText(post.Message, e.Url) is { Length: > 0 } alt ? alt : LinkedPictureFileName(e.Url),
                IsGif = isGif && !_unplayableGifs.ContainsKey(e.Url),
                ThumbnailWidth = width,
                ThumbnailHeight = height,
                ThumbnailResolver = ResolvePictureThumbnailAsync,
            };
        }).ToList();
    }

    /// <summary>"Enorme GIF" in "![Enorme GIF](url)"; empty when the picture is a bare address or has no alt text.</summary>
    private static string MarkdownAltText(string message, string url)
    {
        var end = message.IndexOf("](" + url + ")", StringComparison.Ordinal);
        if (end < 0)
        {
            return "";
        }
        var start = message.LastIndexOf("![", end, StringComparison.Ordinal);
        if (start < 0 || message.AsSpan(start + 2, end - start - 2).ContainsAny('\n', ']'))
        {
            return "";
        }
        return message.Substring(start + 2, end - start - 2).Trim();
    }

    /// <summary>The address's last part, query left off: "giphy.gif".</summary>
    private static string LinkedPictureFileName(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && Path.GetFileName(uri.AbsolutePath) is { Length: > 0 } name ? name : url;

    /// <summary>
    /// The box a picture's thumbnail is drawn in: the picture's own shape,
    /// shrunk to fit the largest size allowed — never enlarged, a small
    /// screenshot stays small. The floor keeps a sliver (a 4000 × 30 banner)
    /// something that can still be seen and clicked; the picture is cropped
    /// to fill whatever the box ends up being.
    /// </summary>
    private static (double Width, double Height) ThumbnailBoxFor(long pixelWidth, long pixelHeight, bool alone)
    {
        var maxWidth = alone ? SingleThumbnailMaxWidth : TileThumbnailMaxWidth;
        var maxHeight = alone ? SingleThumbnailMaxHeight : TileThumbnailMaxHeight;
        var scale = Math.Min(1.0, Math.Min(maxWidth / pixelWidth, maxHeight / pixelHeight));
        return (
            Math.Max(ThumbnailMinSide, Math.Round(pixelWidth * scale)),
            Math.Max(ThumbnailMinSide, Math.Round(pixelHeight * scale)));
    }

    /// <summary>How many folded messages are remembered — a few years of folding at any sensible pace, about 60 KB of settings file.</summary>
    private const int MaxRememberedCollapsedImages = 2_000;

    /// <summary>Settings.CollapsedImagePostIds as a set, for the lookup made on every message built.</summary>
    private HashSet<string> _collapsedImagePosts = [];

    /// <summary>
    /// Bound to the arrow above a message's pictures: folds them away to that
    /// one line, or brings them back. Remembered in the settings file, so a
    /// picture folded once stays folded on the next launch.
    /// </summary>
    [RelayCommand]
    private void ToggleImagesCollapsed(MessageItem message)
    {
        var collapse = !message.AreImagesCollapsed;
        if (collapse && _playingGif is { } playing && message.Pictures.Contains(playing))
        {
            StopGifPlayback();
        }
        message.AreImagesCollapsed = collapse;

        var ids = Settings.CollapsedImagePostIds.Where(id => id != message.Id).ToList();
        if (collapse)
        {
            ids.Add(message.Id);
            if (ids.Count > MaxRememberedCollapsedImages)
            {
                ids.RemoveRange(0, ids.Count - MaxRememberedCollapsedImages);
            }
        }
        _collapsedImagePosts = [.. ids];
        // A new list, not the same one changed: the assignment is what saves the settings.
        Settings.CollapsedImagePostIds = ids;
    }

    /// <summary>Settings.CollapsedLinkPreviewPostIds as a set, like _collapsedImagePosts.</summary>
    private HashSet<string> _collapsedLinkPreviewPosts = [];

    /// <summary>Bound to the arrow above a link's preview card: folds it to that line or brings it back, remembered like the pictures.</summary>
    [RelayCommand]
    private void ToggleLinkPreviewCollapsed(MessageItem message)
    {
        var collapse = !message.IsLinkPreviewCollapsed;
        message.IsLinkPreviewCollapsed = collapse;

        var ids = Settings.CollapsedLinkPreviewPostIds.Where(id => id != message.Id).ToList();
        if (collapse)
        {
            ids.Add(message.Id);
            if (ids.Count > MaxRememberedCollapsedImages)
            {
                ids.RemoveRange(0, ids.Count - MaxRememberedCollapsedImages);
            }
        }
        _collapsedLinkPreviewPosts = [.. ids];
        Settings.CollapsedLinkPreviewPostIds = ids;
    }

    /// <summary>The GIF playing right now, if any — there is only ever one.</summary>
    private PictureItem? _playingGif;
    private GifPlayer? _gifPlayer;
    private CancellationTokenSource? _gifPlayback;

    /// <summary>GIFs that turned out not to be playable (one frame, too large, unreadable), by file id or address: they get no badge and open like any picture from then on.</summary>
    private readonly ConcurrentDictionary<string, bool> _unplayableGifs = new();

    private static string PictureKey(PictureItem picture) => picture switch
    {
        AttachmentItem attachment => attachment.Id,
        LinkedPictureItem linked => linked.Url,
        _ => "",
    };

    /// <summary>
    /// Bound to a click on a picture under a message. A GIF plays in place,
    /// or stops; anything else — including a GIF that can't be played — opens
    /// as before: an attachment in the system's viewer, a linked picture at
    /// its address in the browser.
    ///
    /// An attached GIF's own file is fetched for this (its thumbnail comes
    /// from the server's still preview of it) and kept in the same disk cache
    /// as an opened attachment. A linked GIF is the very file its thumbnail
    /// was decoded from, already in the link-picture cache.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ClickPictureAsync(PictureItem picture)
    {
        if (!picture.IsGif)
        {
            await OpenPictureAsync(picture);
            return;
        }
        if (picture.IsDownloading)
        {
            return;
        }
        if (picture == _playingGif)
        {
            StopGifPlayback();
            return;
        }
        StopGifPlayback();

        picture.IsDownloading = true;
        GifPlayer? player;
        try
        {
            var path = picture switch
            {
                AttachmentItem attachment => await _service.GetFilePathAsync(_session.BaseUrl, _session.Token, attachment.Id, attachment.FileName),
                LinkedPictureItem linked => await _service.GetLinkPreviewImagePathAsync(linked.Url),
                _ => throw new InvalidOperationException("A picture of no known kind."),
            };
            var (width, height, scaling) = (picture.ThumbnailWidth, picture.ThumbnailHeight, DisplayScaling);
            player = await Task.Run(() => GifPlayer.TryOpen(path, width, height, scaling));
        }
        catch (MattermostServiceException ex)
        {
            // An attachment the server refused is worth saying; a linked
            // picture some other site wouldn't hand over is not — it opens in
            // the browser, which will say what it has to say.
            if (picture is AttachmentItem)
            {
                ErrorMessage = ex.Message;
                return;
            }
            CrashLogger.Write($"gif: could not fetch {PictureKey(picture)}", ex);
            player = null;
        }
        finally
        {
            picture.IsDownloading = false;
        }

        if (player is null)
        {
            _unplayableGifs[PictureKey(picture)] = true;
            picture.IsGif = false;
            await OpenPictureAsync(picture);
            return;
        }

        // Another GIF may have been clicked while this one was downloading.
        StopGifPlayback();
        var playback = new CancellationTokenSource();
        _playingGif = picture;
        _gifPlayer = player;
        _gifPlayback = playback;
        picture.IsGifPlaying = true;

        var token = playback.Token;
        var run = Task.Run(() => player.RunAsync(
            frame => Dispatcher.UIThread.Post(() =>
            {
                // A frame posted just before playback was stopped must not
                // land after the still picture is back.
                if (!token.IsCancellationRequested)
                {
                    picture.ShowFrame(frame);
                }
            }),
            token));
        _gifRun = run;
        try
        {
            await run;
        }
        catch (Exception ex)
        {
            // A file damaged past some frame: it stops there, back to its still picture.
            CrashLogger.Write($"gif: playback of {PictureKey(picture)} failed", ex);
        }

        // Ran out on its own (a GIF set to play a fixed number of times).
        if (!token.IsCancellationRequested && _playingGif == picture)
        {
            StopGifPlayback();
        }
    }

    /// <summary>Bound to the "open" button on a GIF's corner, and what a click on any other picture does.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenPictureAsync(PictureItem picture)
    {
        switch (picture)
        {
            case AttachmentItem attachment:
                await OpenAttachmentAsync(attachment);
                break;
            case LinkedPictureItem linked:
                OpenInBrowser(linked.Url);
                break;
        }
    }

    /// <summary>The background loop of the GIF playing, so its bitmaps are only freed once it has really stopped drawing into them.</summary>
    private Task? _gifRun;

    /// <summary>
    /// Puts the playing GIF back to its still picture and frees what playback
    /// held. The two frame bitmaps are freed once the background loop has
    /// ended and a moment has passed: the loop may be halfway through drawing
    /// a frame, and the screen may still be drawing the last one shown.
    /// Called on a second click, when another GIF starts, when the picture
    /// scrolls out of sight or is folded away, and when the window is
    /// minimised or sent to the tray.
    /// </summary>
    public void StopGifPlayback()
    {
        if (_playingGif is not { } picture)
        {
            return;
        }
        var player = _gifPlayer;
        var run = _gifRun ?? Task.CompletedTask;
        _gifPlayback?.Cancel();
        _gifPlayback?.Dispose();
        _gifPlayback = null;
        _gifPlayer = null;
        _gifRun = null;
        _playingGif = null;
        picture.IsGifPlaying = false;
        picture.ShowFrame(null);
        if (player is not null)
        {
            _ = ReleaseGifBuffersAsync(player, run);
        }
    }

    private static async Task ReleaseGifBuffersAsync(GifPlayer player, Task run)
    {
        try
        {
            await run;
        }
        catch
        {
            // Already logged where playback was awaited; the bitmaps go all the same.
        }
        await Task.Delay(TimeSpan.FromSeconds(2));
        player.ReleaseBuffers();
    }

    /// <summary>Called by the view when a picture leaves the screen — scrolled away, or its row handed to another message.</summary>
    public void OnPictureOutOfSight(PictureItem picture)
    {
        if (picture == _playingGif)
        {
            StopGifPlayback();
        }
    }

    /// <summary>Linked pictures follow the link-preview setting; switching it shows or hides them on every message at once.</summary>
    private void ApplyLinkedPicturesSetting()
    {
        var show = Settings.ShowLinkPreviews;
        if (!show && _playingGif is LinkedPictureItem)
        {
            StopGifPlayback();
        }
        foreach (var message in Messages)
        {
            message.ShowsLinkedPictures = show;
        }
    }

    private async Task ResolvePictureThumbnailAsync(PictureItem item)
    {
        // Same as ResolveLinkPreviewImageAsync: the request arrives from
        // inside a binding reading Thumbnail, which must return first.
        await Task.Yield();

        var bitmap = item switch
        {
            AttachmentItem { ThumbnailFromOriginal: true } attachment => await GetPictureThumbnailBitmapAsync(
                attachment.Id, () => _service.GetFilePathAsync(_session.BaseUrl, _session.Token, attachment.Id, attachment.FileName), item.ThumbnailWidth, item.ThumbnailHeight),
            AttachmentItem attachment => await GetPictureThumbnailBitmapAsync(
                attachment.Id, () => _service.GetFilePreviewPathAsync(_session.BaseUrl, _session.Token, attachment.Id), item.ThumbnailWidth, item.ThumbnailHeight),
            // A linked picture has no server-made preview: its thumbnail is
            // decoded from the file itself — a GIF's first frame.
            LinkedPictureItem linked when Settings.ShowLinkPreviews => await GetPictureThumbnailBitmapAsync(
                linked.Url, () => _service.GetLinkPreviewImagePathAsync(linked.Url), item.ThumbnailWidth, item.ThumbnailHeight),
            _ => null,
        };
        if (bitmap is not null)
        {
            item.Thumbnail = bitmap;
        }
    }

    /// <summary>Same shape as GetLinkPreviewImageBitmapAsync, for a picture under a message — cached per file id or address, decoded to its box.</summary>
    private async Task<Bitmap?> GetPictureThumbnailBitmapAsync(string id, Func<Task<string>> fetchPath, double boxWidth, double boxHeight)
    {
        // The same picture is always given the same box, except in the rare
        // message edited from one picture to several — hence the size in the key.
        var key = $"{id}@{boxWidth}x{boxHeight}";
        if (_attachmentThumbnailCache.TryGet(key, out var cached))
        {
            return cached;
        }
        if (_attachmentThumbnailFailures.TryGetValue(id, out var retryNotBefore) && DateTime.UtcNow < retryNotBefore)
        {
            return null;
        }
        await _imageFetchThrottle.WaitAsync();
        try
        {
            if (_attachmentThumbnailCache.TryGet(key, out cached))
            {
                return cached;
            }
            var path = await fetchPath();
            var scaling = DisplayScaling;
            Bitmap bitmap;
            try
            {
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToCover(path, boxWidth, boxHeight, scaling));
            }
            catch (Exception ex)
            {
                CrashLogger.Write($"thumbnail: decode failed for {id} at {path}, retrying once", ex);
                TryDeleteFile(path);
                path = await fetchPath();
                bitmap = await Task.Run(() => CardImageDecoder.DecodeToCover(path, boxWidth, boxHeight, scaling));
            }
            _attachmentThumbnailCache.Add(key, bitmap);
            return bitmap;
        }
        catch (Exception ex)
        {
            // That one picture stays an empty box — still clickable, still opens.
            CrashLogger.Write($"thumbnail: gave up on {id}", ex);
            if (_attachmentThumbnailFailures.Count > 500)
            {
                _attachmentThumbnailFailures.Clear();
            }
            _attachmentThumbnailFailures[id] = DateTime.UtcNow + LinkPreviewRetryAfterFailure;
            return null;
        }
        finally
        {
            _imageFetchThrottle.Release();
        }
    }

    private static string FormatTime(long createAtMillis) =>
        DateTimeOffset.FromUnixTimeMilliseconds(createAtMillis).ToLocalTime().ToString("HH:mm");

    private static string BuildTypingIndicatorText(List<string> names) => names.Count switch
    {
        0 => "",
        1 => Loc.S.TypingOne(names[0]),
        2 => Loc.S.TypingTwo(names[0], names[1]),
        _ => Loc.S.TypingMany,
    };

    /// <summary>Search results can span months, so — unlike the plain message list — the date matters, not just the time.</summary>
    private static string FormatSearchResultTime(long createAtMillis) =>
        DateTimeOffset.FromUnixTimeMilliseconds(createAtMillis).ToLocalTime().ToString(Loc.S.SearchResultTimeFormat, Loc.Culture);

    /// <summary>A single-line, length-capped preview for a reply's quoted-root block — a citation, not the full message.</summary>
    private static string TruncateQuote(string text)
    {
        const int maxLength = 120;
        var plain = MessageTextParser.ToPlainText(text);
        var singleLine = string.Join(' ', plain.Split('\n', StringSplitOptions.RemoveEmptyEntries)).Trim();
        return singleLine.Length > maxLength ? TextTruncation.Head(singleLine, maxLength).TrimEnd() + "…" : singleLine;
    }

    internal static string AvatarColorFor(string userId)
    {
        var hash = 0;
        foreach (var ch in userId)
        {
            hash = unchecked(hash * 31 + ch);
        }
        // Math.Abs throws on int.MinValue: an id that happened to hash to it
        // would have crashed every screen showing that person. Everything else
        // keeps the colour it has always had.
        return AvatarPalette[hash == int.MinValue ? 0 : Math.Abs(hash) % AvatarPalette.Length];
    }
}
