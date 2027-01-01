using System;

namespace Almatter.App.Localization;

/// <summary>
/// Every piece of text the interface shows, for one language. The texts
/// themselves live in Strings.French.cs and Strings.English.cs; this file
/// only says which ones exist.
///
/// Each one is <c>required</c>, so a language file that forgets one does
/// not build — the error names the text that is missing. A plain text is a
/// <c>string</c>; one that has something slotted into it (a name, a count)
/// is a small function, so each language can put the pieces in its own
/// order and handle its own plurals.
/// </summary>
public sealed partial class Strings
{
    // ── Login window ─────────────────────────────────────────────────
    public required string LoginWindowTitle { get; init; }
    public required string LoginHeading { get; init; }
    public required string LoginServer { get; init; }
    public required string LoginServerPlaceholder { get; init; }
    public required string LoginId { get; init; }
    public required string LoginIdPlaceholder { get; init; }
    public required string LoginPassword { get; init; }
    public required string LoginButton { get; init; }
    public required string LoginBusy { get; init; }
    public required Func<string, string> LoginFailed { get; init; }
    /// <summary>Shown instead of signing in, the first time, when the server address is plain http.</summary>
    public required string LoginUnencryptedWarning { get; init; }

    // ── Servers ──────────────────────────────────────────────────────
    /// <summary>The sign-in screen's heading when it adds a server to those already saved.</summary>
    public required string AddServerHeading { get; init; }
    public required string LoginCancel { get; init; }
    /// <summary>The server menu's heading, above the saved servers.</summary>
    public required string ServersHeader { get; init; }
    public required string AddServer { get; init; }
    public required string RemoveServer { get; init; }
    /// <summary>Asks before a server is removed; gets the server's name.</summary>
    public required Func<string, string> RemoveServerConfirm { get; init; }
    public required string RemoveServerConfirmButton { get; init; }
    /// <summary>Under a saved server whose session the server refused.</summary>
    public required string ServerSignInAgain { get; init; }
    /// <summary>Tooltip of the team name at the top of the sidebar, which opens the server menu.</summary>
    public required string SwitchServerTip { get; init; }


    // ── Sidebar ──────────────────────────────────────────────────────
    public required string Search { get; init; }
    public required string FavoritesHeader { get; init; }
    public required string FavoritesEmptyHint { get; init; }
    public required string ChannelsHeader { get; init; }
    public required string BrowseChannels { get; init; }
    public required string DirectMessagesHeader { get; init; }
    public required string NewConversation { get; init; }
    public required string ChangeStatus { get; init; }
    public required string ChannelAddFavorite { get; init; }
    public required string ChannelRemoveFavorite { get; init; }
    public required string ChannelMute { get; init; }
    public required string ChannelUnmute { get; init; }
    public required string ChannelRename { get; init; }
    public required string ChannelRestoreName { get; init; }
    public required string ChannelMutedTip { get; init; }

    /// <summary>Followed by the name — in a tooltip and in the rename dialog.</summary>
    public required string OriginalNameLabel { get; init; }

    // ── Presence ─────────────────────────────────────────────────────
    public required string StatusOnline { get; init; }
    public required string StatusAway { get; init; }
    public required string StatusDoNotDisturb { get; init; }
    public required string StatusOffline { get; init; }

    // ── Conversation ─────────────────────────────────────────────────
    public required string PinnedMessages { get; init; }
    public required string ChannelMembers { get; init; }
    public required string ChannelHeader { get; init; }
    public required string ChannelFiles { get; init; }
    public required string NoChannelFiles { get; init; }
    public required string ChannelFilesOffline { get; init; }
    public required string ShowMoreFiles { get; init; }
    public required string SendMessage { get; init; }
    public required Func<string, string> WriteInChannel { get; init; }
    public required string Sending { get; init; }
    public required string Pinned { get; init; }
    public required string Edited { get; init; }
    /// <summary>After the time on a message's name line, when the message was edited.</summary>
    public required string EditedInHeader { get; init; }
    /// <summary>Under a long message cut short, to open the rest.</summary>
    public required string ShowMore { get; init; }
    /// <summary>Under a long message opened in full, to cut it short again.</summary>
    public required string ShowLess { get; init; }
    public required string Open { get; init; }
    public required string Downloading { get; init; }
    public required string Download { get; init; }
    public required string AttachmentSaved { get; init; }
    public required string SaveAttachmentDialogTitle { get; init; }
    public required Func<string, string> SaveAttachmentFailed { get; init; }
    public required Func<int, string> ReplyCount { get; init; }
    /// <summary>The line above several pictures in a message, which folds them away.</summary>
    public required Func<int, string> ImageCount { get; init; }
    public required string CollapseImages { get; init; }
    public required string ExpandImages { get; init; }
    /// <summary>Tooltips of the line above a link's preview card, which folds it away.</summary>
    public required string CollapseLinkPreview { get; init; }
    public required string ExpandLinkPreview { get; init; }
    /// <summary>What a click on an attached GIF does, shown in its tooltip.</summary>
    public required string PlayGif { get; init; }
    public required string StopGif { get; init; }
    public required string Edit { get; init; }
    public required string Delete { get; init; }
    public required string AddReaction { get; init; }
    public required string Reply { get; init; }
    public required string PinToChannel { get; init; }
    public required string UnpinFromChannel { get; init; }
    public required string JumpToLatest { get; init; }
    public required string EditingMessage { get; init; }
    public required string Cancel { get; init; }
    public required string Close { get; init; }
    public required string Save { get; init; }
    public required string AttachFile { get; init; }
    /// <summary>On an attachment chip once every byte is sent, while the server finishes with the file.</summary>
    public required string UploadFinishing { get; init; }
    public required string AttachFilesDialogTitle { get; init; }
    public required string InsertEmoji { get; init; }
    public required string Formatting { get; init; }
    public required string Thread { get; init; }
    public required string ReplyToThreadPlaceholder { get; init; }
    public required string ConnectingToServer { get; init; }
    public required string LoadingTeamsAndChannels { get; init; }
    public required string CopyLink { get; init; }
    /// <summary>Above the real address, when a link's text reads as another site's address.</summary>
    public required string LinkLeadsElsewhere { get; init; }
    public required string CopyMessageLink { get; init; }
    public required string MessageLinkCopied { get; init; }
    public required string DeleteMessageQuestion { get; init; }
    public required string Today { get; init; }
    public required string Yesterday { get; init; }

    /// <summary>.NET date patterns for a day separator — dddd is the weekday, MMMM the month.</summary>
    public required string DaySeparatorFormat { get; init; }
    public required string DaySeparatorFormatWithYear { get; init; }

    /// <summary>The date and time next to a search result, which can be months old.</summary>
    public required string SearchResultTimeFormat { get; init; }

    /// <summary>Bytes, kilobytes, megabytes, gigabytes.</summary>
    public required string[] FileSizeUnits { get; init; }

    public required Func<string, string> TypingOne { get; init; }
    public required Func<string, string, string> TypingTwo { get; init; }
    public required string TypingMany { get; init; }

    // ── Reactions ────────────────────────────────────────────────────
    /// <summary>Stands in for this user in a list of who reacted.</summary>
    public required string You { get; init; }

    /// <summary>Closes a capped list of names: "and 3 others".</summary>
    public required Func<int, string> OtherPeople { get; init; }

    /// <summary>The names joined into one phrase: "Alice, Bob and Carol".</summary>
    public required Func<string, string, string> JoinLastName { get; init; }

    /// <summary>(who, includes you, how many people, emoji name) → the reaction pill's tooltip.</summary>
    public required Func<string, bool, int, string, string> ReactedWith { get; init; }

    // ── Formatting toolbar ───────────────────────────────────────────
    public required string FormatBold { get; init; }
    public required string FormatItalic { get; init; }
    public required string FormatStrikethrough { get; init; }
    public required string FormatHeading { get; init; }
    public required string FormatQuote { get; init; }
    public required string FormatBulletList { get; init; }
    public required string FormatNumberedList { get; init; }
    public required string FormatCode { get; init; }
    public required string FormatCodeBlock { get; init; }
    public required string FormatLink { get; init; }
    public required string FormatRule { get; init; }
    public required string FormatTable { get; init; }

    /// <summary>Typed into the message itself, selected, ready to be typed over.</summary>
    public required string LinkTextPlaceholder { get; init; }
    public required Func<int, string> TableColumn { get; init; }

    // ── Panels ───────────────────────────────────────────────────────
    public required string SearchPersonPlaceholder { get; init; }
    public required string Searching { get; init; }
    public required string NoPersonMatches { get; init; }
    public required string FilterByNamePlaceholder { get; init; }
    public required string LoadingChannels { get; init; }
    public required string NoChannelsToJoin { get; init; }
    public required string Join { get; init; }
    public required string SearchMessagePlaceholder { get; init; }
    public required string FindConversationPlaceholder { get; init; }
    public required string NoResults { get; init; }
    public required string NoPinnedMessages { get; init; }
    public required string GoToMessage { get; init; }
    public required string RenameForMe { get; init; }
    public required string RenamePlaceholder { get; init; }
    public required string RenameOnlyYou { get; init; }

    // ── Emoji picker ─────────────────────────────────────────────────
    public required string ChooseReaction { get; init; }
    public required string SearchEmojiPlaceholder { get; init; }
    public required string SkinToneHeader { get; init; }
    public required string NoEmojiMatches { get; init; }
    public required string MostUsedEmoji { get; init; }
    public required string StandardEmoji { get; init; }
    public required string CustomEmoji { get; init; }
    public required string SkinToneDefault { get; init; }
    public required string SkinToneLight { get; init; }
    public required string SkinToneMediumLight { get; init; }
    public required string SkinToneMedium { get; init; }
    public required string SkinToneMediumDark { get; init; }
    public required string SkinToneDark { get; init; }

    // ── Settings ─────────────────────────────────────────────────────
    public required string SettingsTitle { get; init; }
    public required string SettingsLanguage { get; init; }
    public required string SettingsAppearance { get; init; }
    public required string SettingsPageText { get; init; }
    public required string SettingsPageMessages { get; init; }
    public required string SettingsPageGeneral { get; init; }
    public required string SettingsMode { get; init; }
    public required string ThemeSystem { get; init; }
    public required string ThemeLight { get; init; }
    public required string ThemeDark { get; init; }
    public required string ThemeSystemHint { get; init; }
    public required string AccentLabel { get; init; }
    public required string AccentBlue { get; init; }
    public required string AccentTeal { get; init; }
    public required string AccentGreen { get; init; }
    public required string AccentAmber { get; init; }
    public required string AccentRose { get; init; }
    public required string AccentViolet { get; init; }
    /// <summary>The logo-colour picker in Apparence.</summary>
    public required string ReducedContrast { get; init; }
    public required string ReducedContrastHint { get; init; }
    public required string SettingsTheme { get; init; }
    public required string ThemeAlmatterTag { get; init; }
    public required string ThemeFollowsModeTag { get; init; }
    public required string ThemeHintNone { get; init; }
    public required Func<string, string> ThemeHintActive { get; init; }
    public required string ThemeHintSalon { get; init; }
    public required string ThemeHintGraphite { get; init; }
    public required string ThemeHintSapin { get; init; }
    public required string ThemeHintCadran { get; init; }
    public required string ThemeHintAutumn { get; init; }
    public required string AutumnAccentRust { get; init; }
    public required string AutumnAccentGold { get; init; }
    public required string AutumnAccentMoss { get; init; }
    public required string SettingsFont { get; init; }
    public required string FontSystem { get; init; }
    public required string FontMattermostHint { get; init; }
    public required string SettingsEmoji { get; init; }
    public required string EmojiTwemojiHint { get; init; }
    public required string SettingsMessageFontSize { get; init; }
    /// <summary>The hint under the size picker; given min, Normale's value and max, already formatted.</summary>
    public required Func<string, string, string, string> FontSizeRangeHint { get; init; }
    public required string FontSizeNormal { get; init; }
    public required string FontSizeDecrease { get; init; }
    public required string FontSizeIncrease { get; init; }
    public required string SoundForAllMessages { get; init; }
    public required string SoundForAllMessagesHint { get; init; }
    public required string SettingsPageSound { get; init; }
    public required string NotificationSoundLabel { get; init; }
    public required string NotificationSoundHint { get; init; }
    public required string SoundPlay { get; init; }
    public required string SoundDefault { get; init; }
    public required string SoundDrop { get; init; }
    public required string SoundChime { get; init; }
    public required string SoundGlass { get; init; }
    public required string SoundWood { get; init; }
    public required string SoundBreath { get; init; }
    public required string SoundBubble { get; init; }
    public required string LinkPreviews { get; init; }
    public required string LinkPreviewsHint { get; init; }
    public required string ColoredAuthorNames { get; init; }
    public required string ColoredAuthorNamesHint { get; init; }
    public required string ClickOpensThread { get; init; }
    public required string ClickOpensThreadHint { get; init; }
    public required string PerformanceMode { get; init; }
    public required string PerformanceModeHint { get; init; }
    public required string OriginalNameTips { get; init; }
    public required string OriginalNameTipsHint { get; init; }
    public required string SettingsAccount { get; init; }
    public required string LogOut { get; init; }
    public required string SettingsPageProfile { get; init; }
    public required string ProfileHint { get; init; }
    public required string ProfileFirstName { get; init; }
    public required string ProfileLastName { get; init; }
    public required string ProfileNickname { get; init; }
    public required string ProfileNicknameHint { get; init; }
    public required string ProfileUsername { get; init; }
    public required string ProfileUsernameHint { get; init; }
    public required string ProfileShownAs { get; init; }
    public required string ProfileShownAsHint { get; init; }
    public required string ProfileLockedHint { get; init; }
    public required string ProfileSave { get; init; }
    public required string ProfileReset { get; init; }
    public required string ProfileSaved { get; init; }
    public required Func<string, string> ProfileSaveFailed { get; init; }
    public required Func<string, string> ProfileLoadFailed { get; init; }
    /// <summary>The longest name allowed, in characters.</summary>
    public required Func<int, string> ProfileNameInvalid { get; init; }

    // ── Updates ──────────────────────────────────────────────────────
    /// <summary>The settings switch, and the explanation under it — which says what is sent where.</summary>
    public required string CheckForUpdates { get; init; }
    public required string CheckForUpdatesHint { get; init; }
    public required Func<string, string> InstalledVersion { get; init; }
    public required string CheckForUpdatesNow { get; init; }
    public required string UpdateChecking { get; init; }
    public required string UpdateUpToDate { get; init; }
    public required string UpdateCheckFailed { get; init; }
    /// <summary>The banner: "Almatter 0.15.0 est disponible." then "Vous avez la 0.14.0."</summary>
    public required Func<string, string> UpdateAvailable { get; init; }
    public required Func<string, string> UpdateYouHave { get; init; }
    public required string UpdateOpenPage { get; init; }
    public required string UpdateSkip { get; init; }
    public required string UpdateLater { get; init; }
    /// <summary>Once the installer is downloaded and its signature checked: "Almatter 0.18.0 est prête."</summary>
    public required Func<string, string> UpdateReady { get; init; }
    public required string UpdateRestart { get; init; }
    public required string UpdateRestarting { get; init; }
    public required string UpdateWhatsNew { get; init; }
    /// <summary>When the installer could not be started after all: the banner falls back to the GitHub page.</summary>
    public required string UpdateInstallFailed { get; init; }

    // ── Notifications and taskbar ────────────────────────────────────
    public required string Someone { get; init; }
    public required Func<string, string> ReactedToYourMessage { get; init; }
    public required Func<string, string, string> ReactedToQuote { get; init; }
    public required string TaskbarNewMessages { get; init; }

    /// <summary>The label on the red rule above the first message the reader hasn't seen. In capitals.</summary>
    public required string NewMessagesMarker { get; init; }
    public required string ChannelStartChannel { get; init; }
    public required string ChannelStartConversation { get; init; }
    public required string LoadingOlderMessages { get; init; }
    public required Func<int, string> TaskbarNotifications { get; init; }

    /// <summary>What a desktop that draws buttons on notifications (Linux) puts on the one that opens the message.</summary>
    public required string NotificationOpenAction { get; init; }

    // ── Errors ───────────────────────────────────────────────────────
    public required Func<string, string> UnexpectedError { get; init; }
    public required string UnknownTeam { get; init; }
    public required string NoTeamFound { get; init; }
    public required string NoChannelFound { get; init; }
    public required string UnknownChannel { get; init; }
    public required string UnknownUser { get; init; }
    public required string ErrorConnectionInterrupted { get; init; }
    public required Func<string, string> ErrorUnreadableResponse { get; init; }

    /// <summary>The server refused the saved sign-in (expired, revoked, password changed) — shown on the login screen the app goes back to.</summary>
    public required string ErrorSessionExpired { get; init; }
}
