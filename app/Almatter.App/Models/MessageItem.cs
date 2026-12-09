using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Almatter.App.Localization;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

public sealed partial class MessageItem : ObservableObject
{
    public required string Id { get; init; }
    public required string AuthorUserId { get; init; }
    public required string AuthorName { get; init; }
    public required string AuthorInitials { get; init; }
    public required string AvatarHex { get; init; }
    public required string TimeLabel { get; init; }
    public required long CreateAtMillis { get; init; }
    public required string Text { get; set; }
    public bool IsMine { get; init; }

    /// <summary>The thread this message belongs to — null for a top-level message (not itself a reply). Set on the main list's copy of a message so its "Répondre" button opens the actual thread, not a fresh one rooted on the reply itself.</summary>
    public string? ThreadRootId { get; init; }

    /// <summary>What "Répondre" opens: the thread this message already belongs to, or itself if it isn't a reply yet — either way, exactly what OpenThreadCommand expects.</summary>
    public string ReplyTargetId => ThreadRootId ?? Id;

    /// <summary>
    /// A lightweight citation of the message this one replies to — the
    /// thread root's author and a truncated excerpt, resolved synchronously
    /// from whatever's already loaded when this row was built (see
    /// MainViewModel.PopulateMessages). Deliberately never filled in later:
    /// this row lives in a virtualized list, and a property that changes
    /// this row's height after it's already been realized visibly jumps the
    /// whole conversation (the same reason inline message editing was moved
    /// into the composer). Null — and no quote shown — when this isn't a
    /// reply, or its root wasn't in the currently-loaded batch.
    /// </summary>
    public string? QuotedAuthorName { get; init; }
    public string? QuotedText { get; init; }
    public bool HasQuotedMessage => QuotedAuthorName is not null;

    /// <summary>The server's opengraph preview for this message's first link, if any — see LinkPreviewItem.</summary>
    public LinkPreviewItem? LinkPreview { get; init; }
    public bool HasLinkPreview => LinkPreview is not null;

    /// <summary>
    /// The reader folded the link's preview card away with the arrow above
    /// it, like the pictures (see AreImagesCollapsed). Remembered across
    /// restarts — see MainViewModel.ToggleLinkPreviewCollapsed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownLinkPreview))]
    [NotifyPropertyChangedFor(nameof(LinkPreviewToggleTip))]
    public partial bool IsLinkPreviewCollapsed { get; set; }

    /// <summary>
    /// The preview while it is unfolded, null while folded. The card is built
    /// from this, so a folded card is not built at all and its picture is
    /// never fetched.
    /// </summary>
    public LinkPreviewItem? ShownLinkPreview => IsLinkPreviewCollapsed ? null : LinkPreview;

    /// <summary>The line above the card: the site's name, or its address when it gives none.</summary>
    public string LinkPreviewToggleLabel => LinkPreview switch
    {
        null => "",
        { HasSiteName: true } preview => preview.SiteName,
        var preview => Uri.TryCreate(preview.Url, UriKind.Absolute, out var uri) ? uri.Host : preview.Url,
    };

    public string LinkPreviewToggleTip => IsLinkPreviewCollapsed ? Loc.S.ExpandLinkPreview : Loc.S.CollapseLinkPreview;

    /// <summary>The message this one links to, when it holds a link to another message — see LinkedMessageItem. Set once when the row is built, for the same row-height reason as the quote above.</summary>
    public LinkedMessageItem? LinkedMessage { get; init; }
    public bool HasLinkedMessage => LinkedMessage is not null;

    /// <summary>Flips on for a moment after "Copier le lien", so the chain button shows a check mark as confirmation.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyLinkTip))]
    public partial bool IsLinkJustCopied { get; set; }

    public string CopyLinkTip => IsLinkJustCopied ? Loc.S.MessageLinkCopied : Loc.S.CopyMessageLink;

    /// <summary>True once this message has been edited (Mattermost's own edit_at &gt; 0) — shown as "· modifié" after the time, or under the text of a message that has no name line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEditedInHeader))]
    [NotifyPropertyChangedFor(nameof(ShowsEditedBelow))]
    public partial bool IsEdited { get; set; }

    /// <summary>"· modifié" sits after the time on the name line, which costs the row no height.</summary>
    public bool ShowsEditedInHeader => IsEdited && ShowHeader;

    /// <summary>A message grouped under the one above has no name line: its "(modifié)" stays under the text.</summary>
    public bool ShowsEditedBelow => IsEdited && !ShowHeader;

    /// <summary>
    /// True while this specific message is loaded into the composer for
    /// editing — purely a background tint (see RowBackground) so it's
    /// visually clear which message is being edited without changing this
    /// row's own size at all. Editing itself happens in the composer, not
    /// inline here: an inline edit box used to change this row's height,
    /// and with the message list virtualized, that made the whole
    /// conversation visibly jump/scroll the moment you clicked "modifier".
    /// </summary>
    [ObservableProperty]
    public partial bool IsBeingEdited { get; set; }

    /// <summary>
    /// The first message that arrived since the user last had this channel
    /// open: a red "Nouveau" rule is drawn above it, until the channel is
    /// left. Set once, when the channel is opened (see MainViewModel.ApplyNewMessagesMarker).
    /// </summary>
    [ObservableProperty]
    public partial bool IsFirstUnread { get; set; }

    /// <summary>The message names this user (@username, @channel, @all, @here): the row is tinted, as the official clients do.</summary>
    public bool MentionsMe { get; init; }

    /// <summary>Applies a server-confirmed edit — clears the cached Blocks so it re-parses the new text next time it's bound.</summary>
    public void ApplyEditedText(string newText)
    {
        Text = newText;
        _blocks = null;
        IsEdited = true;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Blocks));
    }

    /// <summary>True when this message follows one from the same author less than two minutes ago — the avatar/name header is skipped, official-client style, so a quick back-to-back exchange doesn't repeat it for every line.</summary>
    /// <remarks>Settable for the one message whose predecessor changes after it
    /// is shown: the first one, when older messages are loaded above it.</remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowPadding))]
    [NotifyPropertyChangedFor(nameof(ShowHeader))]
    [NotifyPropertyChangedFor(nameof(ShowsEditedInHeader))]
    [NotifyPropertyChangedFor(nameof(ShowsEditedBelow))]
    public partial bool IsContinuation { get; set; }

    /// <summary>
    /// The channel's name, on the first message of a channel whose very first
    /// message is shown: a "this is the start" card is drawn above it. Null
    /// on every other message.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChannelStart))]
    public partial string? ChannelStartTitle { get; set; }

    public bool HasChannelStart => ChannelStartTitle is not null;

    /// <summary>The card's text under the name: a channel's or a conversation's start.</summary>
    [ObservableProperty]
    public partial string ChannelStartText { get; set; } = "";

    /// <summary>Extra breathing room above a new sender's first message so it doesn't crowd the previous person's last line — a continuation (same sender, grouped) stays snug underneath it instead.</summary>
    /// <remarks>A row that names the reader starts 10 px further left, for its bar
    /// (see the "mention" style in MainWindow.axaml): 2 of border and these
    /// 8 put its content back in line.</remarks>
    public Thickness RowPadding => new(MentionsMe ? 8 : 0, IsContinuation ? 4 : 16, 8, 4);

    /// <summary>
    /// The day this message was sent ("Aujourd'hui", "Hier", "mardi 3 juin"),
    /// drawn as a separator line above it — null for a message falling on the
    /// same local day as the one before it, so exactly one separator appears
    /// per date change. Decided once, when the row is built (see
    /// MainViewModel.DateSeparatorFor): whether a row carries a separator at
    /// all is what sets its height, and with the list virtualized, a height
    /// that changes under the reader visibly jumps the conversation. Only the
    /// wording is refreshed later, when the app is left open past midnight and
    /// yesterday's "Aujourd'hui" has to become "Hier".
    /// </summary>
    [ObservableProperty]
    public partial string? DateSeparatorLabel { get; set; }

    public bool HasDateSeparator => DateSeparatorLabel is not null;

    public ObservableCollection<ReactionItem> Reactions { get; init; } = [];
    public ObservableCollection<AttachmentItem> Attachments { get; init; } = [];

    /// <summary>
    /// How many replies the thread has. Changes while the message is on screen —
    /// someone answers — and used to be fixed at the moment the row was built,
    /// so "2 réponses" stayed as it was until the channel was reopened.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThreadReplies))]
    [NotifyPropertyChangedFor(nameof(ThreadReplyLabel))]
    public partial int ThreadReplyCount { get; set; }

    public bool HasThreadReplies => ThreadReplyCount > 0;
    public string ThreadReplyLabel => Loc.S.ReplyCount(ThreadReplyCount);
    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>
    /// The attachments shown as thumbnails, and the ones shown as file cards —
    /// two lists because they are laid out differently (pictures side by
    /// side, cards one under the other). Split once: a message's attachments
    /// are fixed when its row is built.
    /// </summary>
    public IReadOnlyList<AttachmentItem> FileAttachments => _fileAttachments ??= Attachments.Where(a => !a.IsImage).ToList();
    public bool HasFileAttachments => FileAttachments.Count > 0;

    /// <summary>Pictures the text links to — a Giphy GIF, say. Fixed when the row is built, like the attachments.</summary>
    public IReadOnlyList<LinkedPictureItem> LinkedPictures { get; init; } = [];

    /// <summary>
    /// Linked pictures are fetched from wherever they live, so they follow the
    /// link-preview setting; MainViewModel flips this on every message when it
    /// changes, and the pictures appear or go at once.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Pictures))]
    [NotifyPropertyChangedFor(nameof(HasPictures))]
    [NotifyPropertyChangedFor(nameof(ShowsImages))]
    [NotifyPropertyChangedFor(nameof(ImagesToggleLabel))]
    public partial bool ShowsLinkedPictures { get; set; } = true;

    /// <summary>Everything shown as a picture under the text: attached pictures first, then linked ones.</summary>
    public IReadOnlyList<PictureItem> Pictures => ShowsLinkedPictures
        ? _allPictures ??= [.. Attachments.Where(a => a.IsImage), .. LinkedPictures]
        : _attachedPictures ??= [.. Attachments.Where(a => a.IsImage)];

    public bool HasPictures => Pictures.Count > 0;

    private IReadOnlyList<PictureItem>? _allPictures;
    private IReadOnlyList<PictureItem>? _attachedPictures;

    /// <summary>
    /// The reader folded this message's pictures away with the arrow above
    /// them, leaving only that line. Remembered across restarts — see
    /// MainViewModel.ToggleImagesCollapsed. While folded the thumbnails are
    /// not built, so nothing is downloaded or decoded for them either.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsImages))]
    [NotifyPropertyChangedFor(nameof(ImagesToggleTip))]
    public partial bool AreImagesCollapsed { get; set; }

    public bool ShowsImages => HasPictures && !AreImagesCollapsed;

    /// <summary>The line above the pictures: the picture's name for one, how many for several.</summary>
    public string ImagesToggleLabel => Pictures.Count == 1 ? Pictures[0].Caption : Loc.S.ImageCount(Pictures.Count);

    public string ImagesToggleTip => AreImagesCollapsed ? Loc.S.ExpandImages : Loc.S.CollapseImages;

    private IReadOnlyList<AttachmentItem>? _fileAttachments;
    public bool HasReactions => Reactions.Count > 0;

    /// <summary>Pinned to the channel — drives the marker in the header and the wording of the pin action.</summary>
    [ObservableProperty]
    public partial bool IsPinned { get; set; }

    /// <summary>
    /// A pinned message always shows its header, even when it would
    /// otherwise be grouped under the one above it: the pin marker lives
    /// there, and a pinned message with nowhere to say so isn't much use.
    /// The official client does the same.
    /// </summary>
    public bool ShowHeader => !IsContinuation || IsPinned;

    public string PinActionLabel => IsPinned ? Loc.S.UnpinFromChannel : Loc.S.PinToChannel;

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHeader));
        OnPropertyChanged(nameof(ShowsEditedInHeader));
        OnPropertyChanged(nameof(ShowsEditedBelow));
        OnPropertyChanged(nameof(PinActionLabel));
    }

    /// <summary>True for an outbox entry not yet confirmed by the server — queued while offline, or just fired off and still in flight.</summary>
    public bool IsPending { get; init; }

    /// <summary>Briefly true right after jumping here from a search result, so the message is easy to spot — cleared automatically a couple of seconds later.</summary>
    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }

    /// <summary>The reader opened this long message in full with "Afficher la suite" — see CollapsibleMessageBody. Kept here rather than on the control, which the virtualized list hands to another message once this one scrolls away.</summary>
    [ObservableProperty]
    public partial bool IsBodyExpanded { get; set; }

    /// <summary>
    /// Fills in the picture for a custom emoji someone typed into the text.
    /// Supplied by the ViewModel, which owns the name-to-id table and the
    /// image cache; null leaves such an emoji showing as its shortcode.
    /// </summary>
    public Func<CustomEmojiSegment, Task>? EmojiImageResolver { get; init; }

    private IReadOnlyList<MessageBlock>? _blocks;

    /// <summary>
    /// Parsed on first bind rather than at construction: with the list
    /// virtualized, that confines the work to the messages actually on
    /// screen. Fetching any custom emoji in the text rides along for the
    /// same reason — an emoji in a message nobody has scrolled to is never
    /// downloaded.
    /// </summary>
    public IReadOnlyList<MessageBlock> Blocks => _blocks ??= BuildBlocks();

    private IReadOnlyList<MessageBlock> BuildBlocks()
    {
        var blocks = MessageTextParser.ParseBlocks(Text);
        if (EmojiImageResolver is null)
        {
            return blocks;
        }

        foreach (var block in blocks)
        {
            switch (block)
            {
                case InlineBlock inline:
                    ResolveEmoji(inline.Segments);
                    break;
                case TableBlock table:
                    foreach (var row in table.Rows)
                    {
                        foreach (var cell in row)
                        {
                            ResolveEmoji(cell);
                        }
                    }
                    break;
            }
        }
        return blocks;
    }

    private void ResolveEmoji(IReadOnlyList<MessageTextSegment> segments)
    {
        foreach (var segment in segments)
        {
            if (segment is CustomEmojiSegment custom)
            {
                _ = EmojiImageResolver!(custom);
            }
        }
    }

    public IBrush AvatarBrush => ColorTokens.Solid(AvatarHex);

    /// <summary>The author's name in a readable shade of their avatar colour, so each person stands apart at a glance.</summary>
    public IBrush AuthorNameBrush => ColorTokens.AuthorName(AvatarHex);

    /// <summary>Repaints the author's name after a theme change.</summary>
    public void RefreshAuthorColor() => OnPropertyChanged(nameof(AuthorNameBrush));

    /// <summary>The author's real profile picture, once fetched — null until then (or forever, on a fetch failure), so the colored-initials circle stays as the fallback rather than an empty gap.</summary>
    [ObservableProperty]
    public partial IBrush? AvatarImageBrush { get; set; }

    /// <summary>
    /// The author's presence, drawn as the small colored dot on the corner
    /// of their avatar — the same indicator the DM sidebar carries, so a
    /// person reads the same in a channel, in a thread and in a private
    /// conversation. Deliberately nullable: null means "nobody has asked
    /// the server about this person yet" and hides the dot entirely, rather
    /// than painting a grey "offline" that would be a guess. Filled in and
    /// kept fresh by MainViewModel, which owns the presence table.
    ///
    /// The dot is drawn inside the avatar's own fixed-size box, so it never
    /// changes a row's height — which, with the message list virtualized,
    /// is what would otherwise make the conversation jump under the reader.
    /// </summary>
    [ObservableProperty]
    public partial PresenceStatus? Presence { get; set; }

    public bool HasPresence => Presence is not null;

    public IBrush PresenceBrush => ColorTokens.Presence(Presence ?? PresenceStatus.Offline);

    /// <summary>The presence in words, for the profile card behind the avatar.</summary>
    public string PresenceLabel => PresenceText.Label(Presence ?? PresenceStatus.Offline);

    partial void OnPresenceChanged(PresenceStatus? value) => RefreshPresence();

    /// <summary>Repaints the dot — after a presence change, and after a theme change, since the presence palette is per-theme.</summary>
    public void RefreshPresence()
    {
        OnPropertyChanged(nameof(HasPresence));
        OnPropertyChanged(nameof(PresenceBrush));
        OnPropertyChanged(nameof(PresenceLabel));
    }

    /// <summary>
    /// Drives the row's "tinted" style class rather than a brush: the row
    /// also has a pointer-over tint, and a class lets the accent tint win
    /// over it (see the Border.message-row styles) instead of the two
    /// fighting for the same locally-bound Background. The brush itself is
    /// a DynamicResource, so it follows a theme change on its own.
    /// </summary>
    public bool IsTinted => IsHighlighted || IsBeingEdited;

    /// <summary>A pending bubble is dimmed slightly so it visibly reads as "not confirmed yet" without needing its own layout.</summary>
    public double BodyOpacity => IsPending ? 0.6 : 1.0;

    partial void OnIsHighlightedChanged(bool value) => OnPropertyChanged(nameof(IsTinted));
    partial void OnIsBeingEditedChanged(bool value) => OnPropertyChanged(nameof(IsTinted));

    /// <summary>
    /// Rewords everything this row put into words itself, after the interface
    /// language changes. The day separator is not among them: MainViewModel
    /// rewords those, since only it knows which day is today.
    /// </summary>
    public void RefreshLanguage()
    {
        OnPropertyChanged(nameof(PinActionLabel));
        OnPropertyChanged(nameof(PresenceLabel));
        OnPropertyChanged(nameof(ThreadReplyLabel));
        OnPropertyChanged(nameof(ImagesToggleLabel));
        OnPropertyChanged(nameof(ImagesToggleTip));
        foreach (var attachment in Attachments)
        {
            attachment.RefreshLanguage();
        }
        foreach (var picture in LinkedPictures)
        {
            picture.RefreshLanguage();
        }
        foreach (var reaction in Reactions)
        {
            reaction.ForgetReactors();
        }
    }

    /// <summary>Called after Reactions is cleared and rebuilt in place, so the reactions row's visibility follows.</summary>
    public void NotifyReactionsChanged() => OnPropertyChanged(nameof(HasReactions));
}
