using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Almatter.App.Diagnostics;
using Almatter.App.Localization;
using Almatter.App.Models;
using Almatter.App.Services;
using Almatter.App.ViewModels;

namespace Almatter.App.Views;

public partial class MainWindow : Window
{
    /// <summary>Drag-transfer format carrying the dragged row's channel/DM id — the same id either kind of row uses (see IChannelListItem).</summary>
    private static readonly DataFormat<string> ChannelDragFormat = DataFormat.CreateInProcessFormat<string>("almatter-channel-id");

    private PointerPressedEventArgs? _dragStartArgs;
    private Point? _dragStartPoint;
    private IChannelListItem? _dragCandidateItem;

    /// <summary>The row being dragged, for as long as the drag lasts — its kind decides which Favoris list it can be placed in.</summary>
    private IChannelListItem? _draggedItem;

    /// <summary>Where a drop on Favoris would put the dragged row: just before or after this favorite (the line drawn on it says which). Null: at the end of its list.</summary>
    private IChannelListItem? _dropTargetItem;
    private bool _dropPlaceAfter;

    private IDesktopNotifier? _notifier;
    private SettingsWindow? _settingsWindow;

    /// <summary>
    /// Opens the channel header's bubble a moment after the pointer settles
    /// on its icon — a pointer merely crossing the header on its way
    /// elsewhere opens nothing. A click opens it too (the button's own
    /// Flyout). The bubble then stays while the pointer is on it (links in it
    /// are clickable) and closes once it moves away (the Flyout's ShowMode).
    /// </summary>
    private DispatcherTimer? _channelHeaderHoverTimer;

    private void OnChannelHeaderPointerEntered(object? sender, PointerEventArgs e)
    {
        if (_channelHeaderHoverTimer is null)
        {
            _channelHeaderHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _channelHeaderHoverTimer.Tick += (_, _) =>
            {
                _channelHeaderHoverTimer.Stop();
                if (ChannelHeaderButton.IsPointerOver && ChannelHeaderButton.Flyout is { IsOpen: false } bubble)
                {
                    bubble.ShowAt(ChannelHeaderButton);
                }
            };
        }
        _channelHeaderHoverTimer.Stop();
        _channelHeaderHoverTimer.Start();
    }

    private void OnChannelHeaderPointerExited(object? sender, PointerEventArgs e) => _channelHeaderHoverTimer?.Stop();
    public MainWindow()
    {
        InitializeComponent();

        // Once the window is open, so it has the native handle the Windows
        // notifier routes its click messages through.
        Opened += (_, _) =>
        {
            _notifier ??= DesktopNotifier.Create(this);
            _notifier.Clicked += OnNotificationClicked;
        };
        Closed += (_, _) => _notifier?.Dispose();

        // A message in the selected channel counts as "already read" only
        // while the window is really in front of the user. Activated and
        // Deactivated cover focus; the WindowState watch covers minimising,
        // which on some setups doesn't come with a focus change of its own.
        // The event itself is the truth: IsActive is still false while
        // Activated is being raised, so reading it there (as this used to)
        // reported "background" at the very moment the window came to front.
        Activated += (_, _) => RefreshForegroundState(isActive: true);
        Deactivated += (_, _) => RefreshForegroundState(isActive: false);
        // Belt and braces: a click or a key press in the window is proof
        // enough that someone is looking at it, whatever IsActive reports.
        // Without this, a window whose activation event never reached us
        // stayed "in the background" for good and never marked anything read.
        AddHandler(PointerPressedEvent, (_, _) => AssumeForegroundOnInput(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, _) => AssumeForegroundOnInput(), RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnFilesDragOver);
        AddHandler(DragDrop.DropEvent, OnFilesDropped);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => HideDropFrames());
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                RefreshForegroundState();
            }
        };

        // Remembers the window size across restarts — read once on the way
        // in, written back on the way out. Closing (not Closed) fires while
        // Width/Height are still the real, current values.
        Closing += (_, _) => RememberPlacement();

        // Other saved servers' notifications show here too, whichever
        // server this window has.
        AccountHub.Instance.NotificationReceived += OnBackgroundNotification;
        Closed += (_, _) => AccountHub.Instance.NotificationReceived -= OnBackgroundNotification;
        // The native handle doesn't exist yet at construction time (before
        // the window is actually shown), so the very first title-bar paint
        // has to wait for Opened — later changes (theme switch, Windows'
        // own light/dark setting flipping) are handled where DataContext
        // wires up ThemeResourcesChanged/ColorValuesChanged instead.
        Opened += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                ApplyTitleBarTheme(this);
            }
        };

        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm)
            {
                return;
            }

            Width = vm.Settings.WindowWidth;
            Height = vm.Settings.WindowHeight;
            RestoreWindowPlacement(vm);

            // Clamped rather than trusted: a settings.json edited by hand, or
            // written by a build whose bounds differed, shouldn't be able to
            // start the app with a 12px or a 2000px sidebar.
            var sidebarColumn = AppGrid.ColumnDefinitions[0];
            sidebarColumn.Width = new GridLength(
                Math.Clamp(vm.Settings.SidebarWidth, sidebarColumn.MinWidth, sidebarColumn.MaxWidth));

            NotificationIdentity.Sync();

            ApplyThemeResources(vm);
            vm.ThemeResourcesChanged += (_, _) => ApplyThemeResources(vm);
            vm.ThemeResourcesChanged += (_, _) => ApplyTitleBarTheme(this);
            // Windows flipping light/dark while the app runs: under the
            // "Système" preference this re-resolves the whole palette (which
            // raises ThemeResourcesChanged, repainting everything including
            // the title bar); under an explicit choice it does nothing.
            if (Avalonia.Application.Current?.PlatformSettings is { } platformSettings)
            {
                EventHandler<Avalonia.Platform.PlatformColorValues> onColorValuesChanged = (_, _) => vm.RefreshSystemTheme();
                platformSettings.ColorValuesChanged += onColorValuesChanged;
                // The platform settings outlive this window. A handler left on
                // them keeps the window and its view model — image caches
                // and all — alive after a logout, once per sign-in.
                Closed += (_, _) => platformSettings.ColorValuesChanged -= onColorValuesChanged;
            }

            vm.SettingsRequested += (_, _) => ShowSettingsWindow(vm);

            // The thread panel slides in and out rather than popping. A
            // thread already open when the window gets its view model shows
            // at once: there is nothing for the eye to follow yet.
            if (vm.IsThreadOpen)
            {
                ThreadPanel.IsVisible = true;
                ThreadPanel.Width = ThreadPanelWidth;
                HeaderCaptionReserve.IsVisible = false;
            }
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsThreadOpen))
                {
                    SlideThreadPanel(vm.IsThreadOpen);
                }
            };

            vm.PropertyChanged += (_, e) =>
            {
                // CloseSettingsCommand (Escape in the settings window).
                if (e.PropertyName == nameof(MainViewModel.IsSettingsOpen) && !vm.IsSettingsOpen)
                {
                    _settingsWindow?.Close();
                }
            };

            vm.LoggedOut += (_, _) => PerformLogout();
            vm.SwitchServerRequested += (_, entry) => OnSwitchServerRequested(entry);
            vm.AddServerRequested += (_, _) =>
            {
                if (Desktop is { } desktop)
                {
                    App.ShowSignInDialog(desktop, this);
                }
            };
            vm.RemoveServerRequested += async (_, _) =>
            {
                _settingsWindow?.Close();
                if (Desktop is { } desktop)
                {
                    await App.RemoveServerAsync(desktop, this, vm);
                }
            };
            vm.SessionExpired += (_, _) => PerformLogout(sessionExpired: true);
            // The installer is running: closing every window quits the app
            // (settings saved on the way, as on any close), and the
            // installer starts it again once the files are replaced.
            vm.QuitForUpdateRequested += (_, _) =>
            {
                _settingsWindow?.Close();
                Close();
            };

            // Posted rather than called inline: the message list has just
            // been rebuilt when this fires, and the ScrollViewer's content
            // needs a layout pass first to know where "the end" actually is.
            // Not needed for the thread panel: it isn't virtualized, so a row
            // growing there just pushes what's below it, as it should.
            var readingPosition = new ReadingPositionKeeper(MessagesScroller, MessagesItemsControl, StickToBottomSlack);
            vm.MessageRowsChanging += (_, _) => readingPosition.Capture();

            // A row can still grow after it is first shown (a custom emoji's
            // picture landing); these keep a reader who is on the newest
            // message there instead of letting it slide out of view.
            _messagesFollower = new BottomFollower(MessagesScroller, StickToBottomSlack);
            _threadFollower = new BottomFollower(ThreadScroller, StickToBottomSlack);

            _jumpTarget = new JumpTargetHolder(MessagesScroller, MessagesItemsControl);

            vm.ScrollMessagesToEndRequested += (_, _) =>
            {
                // Back to the newest message on purpose: a jump still holding
                // an older one in the middle would pull the view straight back.
                _jumpTarget.Release();
                Dispatcher.UIThread.Post(() => MessagesScroller.ScrollToEnd(), DispatcherPriority.Background);
            };

            vm.ScrollToMessageRequested += (_, postId) =>
                Dispatcher.UIThread.Post(() => ScrollToMessage(postId), DispatcherPriority.Background);

            vm.MessagesAppended += (_, _) => FollowIfAtBottom(MessagesScroller);

            vm.CopyTextRequested += async (_, text) =>
            {
                try
                {
                    if (Clipboard is { } clipboard)
                    {
                        await clipboard.SetTextAsync(text);
                    }
                }
                catch
                {
                    // Another app holding the clipboard for a moment — the copy just doesn't happen.
                }
            };

            // Drives the floating "back to the latest message" button. Also
            // covers the content growing underneath a reader who has scrolled
            // up, since that changes the extent and raises this too.
            MessagesScroller.ScrollChanged += (_, e) =>
            {
                vm.IsAwayFromLiveTail = DistanceFromBottom(MessagesScroller) > AwayFromTailThreshold;
                // Scrolling up near the top fetches the messages before. Only
                // on a move upwards: a list just rebuilt starts at the top for
                // a moment before it is sent to its end.
                if (e.OffsetDelta.Y < 0 && MessagesScroller.Offset.Y < LoadOlderThreshold)
                {
                    _ = vm.LoadOlderMessagesAsync();
                }
            };
            vm.ThreadRepliesAppended += (_, _) => FollowIfAtBottom(ThreadScroller);

            // Images are decoded for the screen's physical pixels; follow the
            // window when it moves to a monitor with a different scale.
            vm.DisplayScaling = RenderScaling;
            ScalingChanged += (_, _) => vm.DisplayScaling = RenderScaling;

            vm.NotificationReceived += (_, notification) =>
                Dispatcher.UIThread.Post(() => ShowDesktopNotification(notification));

            // The events above only fire on a *change*; a window restored
            // behind another app, or started minimised, would otherwise begin
            // life wrongly counted as being in front of the user.
            RefreshForegroundState();

            vm.UnreadBadgeStateChanged += (_, _) => Dispatcher.UIThread.Post(() => UpdateTaskbarBadge(vm));
            UpdateTaskbarBadge(vm);

            // ComposeText has just been loaded with the message to edit —
            // focus the composer and put the caret at the end so the user
            // can start adjusting the text immediately.
            vm.EditComposerRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                ComposerBox.Focus();
                ComposerBox.CaretIndex = ComposerBox.Text?.Length ?? 0;
            }, DispatcherPriority.Background);

            // Selecting a channel/DM, or opening a thread, should drop the
            // caret straight into the relevant composer — otherwise it's an
            // extra click before typing does anything.
            vm.ComposerFocusRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                ComposerBox.Focus();
                ComposerBox.CaretIndex = ComposerBox.Text?.Length ?? 0;
            }, DispatcherPriority.Background);

            vm.ThreadComposerFocusRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                ThreadComposerBox.Focus();
                ThreadComposerBox.CaretIndex = ThreadComposerBox.Text?.Length ?? 0;
            }, DispatcherPriority.Background);

            // The ViewModel knows what to type but not where the caret is —
            // that only exists on the TextBox, which lives here.
            vm.EmojiInsertRequested += (_, request) =>
                Dispatcher.UIThread.Post(() => InsertEmoji(request.Text, request.IsThread), DispatcherPriority.Background);

            // Opening the picker should leave the keyboard usable: start
            // typing to filter, Enter to take the first match.
            vm.EmojiSearchFocusRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                EmojiSearchBox.Focus();
                EmojiSearchBox.CaretIndex = 0;
            }, DispatcherPriority.Background);

            // The ViewModel only knows which username was picked — replacing
            // the "@partial" token with it needs the composer's actual
            // caret/text, which lives here, not on the ViewModel.
            vm.MentionSuggestionAccepted += (_, username) =>
                Dispatcher.UIThread.Post(() => ApplyMentionSuggestion(username, vm));

            // Opening any of the three find-something panels should drop the
            // caret straight into its box — otherwise it's an extra click
            // before typing does anything. Posted at Background priority so
            // the panel has actually been laid out (it's collapsed until
            // the property flips) by the time focus is set.
            vm.PropertyChanged += (_, e) =>
            {
                TextBox? box = e.PropertyName switch
                {
                    nameof(MainViewModel.IsSearchOpen) when vm.IsSearchOpen => SearchBox,
                    nameof(MainViewModel.IsBrowseChannelsOpen) when vm.IsBrowseChannelsOpen => BrowseChannelsBox,
                    nameof(MainViewModel.IsNewConversationOpen) when vm.IsNewConversationOpen => NewConversationBox,
                    nameof(MainViewModel.IsRenameChannelOpen) when vm.IsRenameChannelOpen => RenameChannelBox,

                    // Closing the emoji picker hands the caret back to the
                    // composer. Not cosmetic: the picker took focus into its
                    // search box, and on close focus would otherwise settle
                    // on whatever comes next in the tree — landing inside the
                    // message list scrolls the list to it, which reads as the
                    // conversation jumping. The composer sits outside the
                    // scroller, so focusing it can't move the conversation.
                    nameof(MainViewModel.IsEmojiPickerOpen) when !vm.IsEmojiPickerOpen =>
                        vm.EmojiPickerReturnsToThread ? ThreadComposerBox : ComposerBox,

                    _ => null,
                };
                if (box is not null)
                {
                    Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Background);
                }
            };

            // The ViewModel can't reach IStorageProvider itself — it's tied
            // to this window (TopLevel), not the DataContext.
            vm.PickFilesAsync = PickFilesAsync;
            vm.PickSavePathAsync = PickSavePathAsync;
        };

        // Tunnel phase: fires before a row's own Button consumes the pointer
        // press for its click, and — attached once on the scroller rather
        // than per-row — works for every row in every section, present or
        // future, without wiring anything into the DataTemplates themselves.
        SidebarScroller.AddHandler(PointerPressedEvent, OnRowPointerPressed, RoutingStrategies.Tunnel);
        SidebarScroller.AddHandler(PointerMovedEvent, OnRowPointerMoved, RoutingStrategies.Tunnel);
        SidebarScroller.AddHandler(PointerReleasedEvent, OnRowPointerReleased, RoutingStrategies.Tunnel);
        SidebarScroller.AddHandler(PointerCaptureLostEvent, OnRowPointerCaptureLost, RoutingStrategies.Tunnel);

        DragDrop.AddDragEnterHandler(FavoritesDropZone, OnFavoritesDragOver);
        DragDrop.AddDragOverHandler(FavoritesDropZone, OnFavoritesDragOver);
        DragDrop.AddDragLeaveHandler(FavoritesDropZone, (_, _) => ClearDropIndicator());
        DragDrop.AddDropHandler(FavoritesDropZone, OnFavoritesDrop);
        DragDrop.AddDragOverHandler(RegularDropZone, OnRegularZoneDragOver);
        DragDrop.AddDropHandler(RegularDropZone, OnRegularZoneDrop);

        // Tunnel phase: TextBox's own class handler inserts the newline
        // during the bubble phase, so a bubble-routed KeyDown (the plain
        // XAML "KeyDown=" attribute) never even sees a plain Enter press —
        // TextBox already marked it handled by the time it would fire.
        ComposerFormattingToolbar.Target = ComposerBox;
        ThreadFormattingToolbar.Target = ThreadComposerBox;
        ComposerButtonsAlignment.Attach(ComposerBox, ComposerButtons);
        ComposerButtonsAlignment.Attach(ThreadComposerBox, ThreadComposerButtons);
        ComposerBox.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        ThreadComposerBox.AddHandler(KeyDownEvent, OnThreadComposerKeyDown, RoutingStrategies.Tunnel);
        ComposerBox.PastingFromClipboard += OnComposerPasting;
        ThreadComposerBox.PastingFromClipboard += OnComposerPasting;
        SearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        SidebarFilterBox.AddHandler(KeyDownEvent, OnSidebarFilterKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnWindowShortcutKeyDown, RoutingStrategies.Tunnel);
        EmojiSearchBox.AddHandler(KeyDownEvent, OnEmojiSearchKeyDown, RoutingStrategies.Tunnel);
        RenameChannelBox.AddHandler(KeyDownEvent, OnRenameChannelKeyDown, RoutingStrategies.Tunnel);

        ComposerBox.TextChanged += (_, _) => UpdateMentionAutocomplete(ComposerBox, isThread: false);
        ThreadComposerBox.TextChanged += (_, _) => UpdateMentionAutocomplete(ThreadComposerBox, isThread: true);
    }

    /// <summary>
    /// DataContext is inherited down the whole visual subtree of a row, so
    /// every descendant (down to the TextBlock actually under the pointer)
    /// reports the same item — walking up and stopping at the FIRST match
    /// would return whatever tiny inner element was hit, not the row
    /// itself. This keeps climbing until the item stops matching, so the
    /// result is the outermost element for that row — the one whose Bounds
    /// actually correspond to "this row" for position/height math.
    /// </summary>
    private static Control? FindChannelListRow(Control? control)
    {
        Control? match = null;
        while (control is not null)
        {
            if (control.DataContext is IChannelListItem)
            {
                match = control;
            }
            control = control.Parent as Control;
        }
        return match;
    }

    private static IChannelListItem? FindChannelListItem(Control? control) =>
        FindChannelListRow(control)?.DataContext as IChannelListItem;

    private void OnRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SidebarScroller).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _dragCandidateItem = FindChannelListItem(e.Source as Control);
        if (_dragCandidateItem is null)
        {
            _dragStartArgs = null;
            _dragStartPoint = null;
            return;
        }

        _dragStartArgs = e;
        _dragStartPoint = e.GetPosition(SidebarScroller);
    }

    /// <summary>
    /// A most-used emoji on a message's hover bar. The button sits inside a
    /// per-message list, so the message is found by walking up to it rather
    /// than passing it through a command parameter (which holds only one value).
    /// </summary>
    private async void OnQuickReactClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: EmojiPickerItem emoji } button
            && button.FindAncestorOfType<ItemsControl>()?.DataContext is MessageItem message
            && DataContext is MainViewModel vm)
        {
            await vm.QuickReactAsync(message, emoji);
        }
    }

    /// <summary>
    /// "Afficher la suite" / "Réduire" under a long message. The message
    /// changes height by hundreds of pixels on the spot, so the view is held
    /// on it: opening shows what follows where the reader was, closing brings
    /// back a message whose top had scrolled out of sight.
    /// </summary>
    private void OnMessageBodyToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MessageItem message } button)
        {
            return;
        }

        var opening = !message.IsBodyExpanded;
        var scroller = button.FindAncestorOfType<ScrollViewer>();
        if (scroller == MessagesScroller)
        {
            if (opening)
            {
                _messagesFollower?.Release();
            }
            // Virtualized: the rows around it are re-estimated when it changes
            // height, and only holding its row still keeps the view from
            // jumping. The jump holder rather than the reading position
            // keeper: it corrects once layout has settled, and a closed message
            // whose row was recycled is brought back — measured on a headless
            // replica, the keeper lost it every time and the view ended up
            // elsewhere, often at the newest message.
            _jumpTarget?.HoldInPlace(message, keepTopInView: !opening);
            message.IsBodyExpanded = opening;
        }
        else if (scroller == ThreadScroller)
        {
            // Not virtualized: what's above stays put by itself.
            if (opening)
            {
                _threadFollower?.Release();
                message.IsBodyExpanded = true;
                return;
            }
            message.IsBodyExpanded = false;
            Dispatcher.UIThread.Post(() => ShowTopOf(button, message, scroller), DispatcherPriority.Background);
        }
        else
        {
            message.IsBodyExpanded = opening;
        }
    }

    /// <summary>
    /// The arrow above a message's pictures. Folding or unfolding changes the
    /// row's height by up to a few hundred pixels, so the view is held on the
    /// message the same way as for "Afficher la suite" above.
    /// </summary>
    private void OnImagesToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MessageItem message } || DataContext is not MainViewModel vm)
        {
            return;
        }
        var collapsing = !message.AreImagesCollapsed;
        if (!collapsing)
        {
            _messagesFollower?.Release();
        }
        _jumpTarget?.HoldInPlace(message, keepTopInView: collapsing);
        vm.ToggleImagesCollapsedCommand.Execute(message);
    }

    /// <summary>The arrow above a link's preview card, holding the view still the same way as for the pictures.</summary>
    private void OnLinkPreviewToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MessageItem message } || DataContext is not MainViewModel vm)
        {
            return;
        }
        var collapsing = !message.IsLinkPreviewCollapsed;
        if (!collapsing)
        {
            _messagesFollower?.Release();
        }
        _jumpTarget?.HoldInPlace(message, keepTopInView: collapsing);
        vm.ToggleLinkPreviewCollapsedCommand.Execute(message);
    }

    /// <summary>
    /// A playing GIF stops once it is out of sight: scrolled out of the view,
    /// or its row taken off screen or handed to another message by the
    /// virtualized list. The attachment last shown is kept in Tag, because
    /// by the time the row says it now shows another one, the old one is gone
    /// from its DataContext.
    /// </summary>
    private void OnPictureViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (sender is Control { DataContext: PictureItem { IsGifPlaying: true } attachment } control
            && !e.EffectiveViewport.Intersects(new Rect(control.Bounds.Size))
            && DataContext is MainViewModel vm)
        {
            vm.OnPictureOutOfSight(attachment);
        }
    }

    private void OnPictureDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control control)
        {
            return;
        }
        if (control.Tag is PictureItem previous && !ReferenceEquals(previous, control.DataContext) && DataContext is MainViewModel vm)
        {
            vm.OnPictureOutOfSight(previous);
        }
        control.Tag = control.DataContext as PictureItem;
    }

    private void OnPictureDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: PictureItem attachment } && DataContext is MainViewModel vm)
        {
            vm.OnPictureOutOfSight(attachment);
        }
    }

    /// <summary>Scrolls up just enough that the message's row — its author line included — starts at the view's top edge, when its top is above it.</summary>
    private static void ShowTopOf(Control inside, MessageItem message, ScrollViewer scroller)
    {
        // The row is the outermost of the unbroken run of ancestors showing this message.
        Visual? row = null;
        foreach (var ancestor in inside.GetVisualAncestors())
        {
            if (ancestor is Control { DataContext: var shown } && ReferenceEquals(shown, message))
            {
                row = ancestor;
            }
            else if (row is not null)
            {
                break;
            }
        }

        if (row?.TranslatePoint(default, scroller)?.Y is { } y && y < 0)
        {
            scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, scroller.Offset.Y + y));
        }
    }

    /// <summary>Starts looking up who reacted as soon as the pointer reaches a reaction pill, so the names are usually ready by the time its tooltip appears.</summary>
    private async void OnReactionPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: ReactionItem reaction } && DataContext is MainViewModel vm)
        {
            await vm.ResolveReactorNamesAsync(reaction);
        }
    }

    /// <summary>
    /// A short move while the button is down promotes the gesture from "an
    /// ordinary click on this row" into a drag — DoDragDropAsync takes over
    /// pointer capture from there, so the row's own click never fires. The
    /// same drag serves every move: into Favoris at a chosen place, within
    /// Favoris, and back out to the regular lists.
    /// </summary>
    private async void OnRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragCandidateItem is null || _dragStartPoint is null || _dragStartArgs is null)
        {
            return;
        }
        if (!e.GetCurrentPoint(SidebarScroller).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var delta = e.GetPosition(SidebarScroller) - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4)
        {
            return;
        }

        var item = _dragCandidateItem;
        var startArgs = _dragStartArgs;
        _dragCandidateItem = null;
        _dragStartPoint = null;
        _dragStartArgs = null;

        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(ChannelDragFormat, item.Id));
        _draggedItem = item;
        try
        {
            await DragDrop.DoDragDropAsync(startArgs, transfer, DragDropEffects.Move);
        }
        finally
        {
            // Dropped anywhere, or cancelled with Escape: no line stays behind.
            _draggedItem = null;
            ClearDropIndicator();
        }
    }

    /// <summary>
    /// Works out, from the pointer's height, where in its own Favoris list
    /// (channels, or direct messages) the dragged row would land, and draws
    /// the insertion line there. Height alone rather than the row under the
    /// pointer: the header, the gaps and the rows of the other list all
    /// still give a sensible place, so the line never vanishes mid-drag.
    /// </summary>
    private void UpdateFavoritesDropTarget(DragEventArgs e)
    {
        if (_draggedItem is not { } dragged || DataContext is not MainViewModel vm)
        {
            return;
        }

        var list = dragged is ChannelItem ? FavoriteChannelsList : FavoriteDirectMessagesList;
        var pointerY = e.GetPosition(list).Y;

        IChannelListItem? target = null;
        var placeAfter = false;
        IChannelListItem? lastAbove = null;
        if (list.IsVisible)
        {
            foreach (var row in list.Items.OfType<IChannelListItem>())
            {
                // The dragged row itself is skipped: placing it next to itself is no move.
                if (row.Id == dragged.Id || row.IsFilteredOut ||
                    list.ContainerFromItem(row) is not { IsVisible: true } container ||
                    container.TranslatePoint(default, list) is not { } top)
                {
                    continue;
                }
                if (pointerY < top.Y + container.Bounds.Height / 2)
                {
                    target = row;
                    break;
                }
                lastAbove = row;
            }
        }
        if (target is null && lastAbove is not null)
        {
            target = lastAbove;
            placeAfter = true;
        }

        _dropTargetItem = target;
        _dropPlaceAfter = placeAfter;
        foreach (var row in vm.FavoriteChannels.Cast<IChannelListItem>().Concat(vm.FavoriteDirectMessages))
        {
            var isTarget = ReferenceEquals(row, target);
            row.ShowDropIndicatorAbove = isTarget && !placeAfter;
            row.ShowDropIndicatorBelow = isTarget && placeAfter;
        }
    }

    private void ClearDropIndicator()
    {
        _dropTargetItem = null;
        if (DataContext is not MainViewModel vm)
        {
            return;
        }
        foreach (var row in vm.FavoriteChannels.Cast<IChannelListItem>().Concat(vm.FavoriteDirectMessages))
        {
            row.ShowDropIndicatorAbove = false;
            row.ShowDropIndicatorBelow = false;
        }
    }

    private void OnRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragCandidateItem = null;
        _dragStartPoint = null;
        _dragStartArgs = null;
    }

    private void OnRowPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _dragCandidateItem = null;
        _dragStartPoint = null;
        _dragStartArgs = null;
    }

    /// <summary>Enter sends the message; Shift+Enter inserts a newline like every other chat client.</summary>
    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (vm.IsMainMentionPopupOpen && TryHandleMentionPopupKey(e, vm))
        {
            return;
        }

        // Same shortcut the official client uses: pressing up in an empty
        // composer jumps straight into editing your own last message,
        // rather than doing nothing (there's no history to navigate here).
        if (e.Key == Key.Up && vm.ComposeText.Length == 0)
        {
            e.Handled = true;
            vm.EditLastOwnMessage();
            return;
        }

        if (e.Key == Key.Escape && vm.IsEditingMessage)
        {
            e.Handled = true;
            vm.CancelEditMessageCommand.Execute(null);
            return;
        }

        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }
        e.Handled = true;
        vm.SendMessageCommand.Execute(null);
    }

    private void OnThreadComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (vm.IsThreadMentionPopupOpen && TryHandleMentionPopupKey(e, vm))
        {
            return;
        }

        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }
        e.Handled = true;
        vm.SendThreadReplyCommand.Execute(null);
    }

    /// <summary>Up/Down move the highlighted suggestion, Enter/Tab accept it, Escape dismisses the popup without touching the composer text — all instead of that key's usual composer behavior while the popup is open.</summary>
    private static bool TryHandleMentionPopupKey(KeyEventArgs e, MainViewModel vm)
    {
        switch (e.Key)
        {
            case Key.Down:
                e.Handled = true;
                vm.MoveMentionSelection(1);
                return true;
            case Key.Up:
                e.Handled = true;
                vm.MoveMentionSelection(-1);
                return true;
            case Key.Enter:
            case Key.Tab:
                e.Handled = true;
                vm.AcceptSelectedMentionSuggestion();
                return true;
            case Key.Escape:
                e.Handled = true;
                vm.CloseMentionPopup();
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Checks whether the caret just moved in or out of an "@partial"
    /// token and, if so, kicks off (or closes) the mention search — called
    /// after every keystroke in either composer via TextChanged.
    /// </summary>
    private void UpdateMentionAutocomplete(TextBox textBox, bool isThread)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var text = textBox.Text ?? "";
        var caret = textBox.CaretIndex;

        if (MentionTextHelper.TryGetMentionQuery(text, caret, out var start, out var query))
        {
            _mentionTokenStart = start;
            _ = vm.UpdateMentionSuggestionsAsync(query, isThread);
        }
        else
        {
            _mentionTokenStart = -1;
            vm.CloseMentionPopup();
        }
    }

    /// <summary>Set by UpdateMentionAutocomplete to the "@" index of whichever composer currently has the popup open — consumed once by ApplyMentionSuggestion.</summary>
    private int _mentionTokenStart = -1;

    private void ApplyMentionSuggestion(string username, MainViewModel vm)
    {
        if (_mentionTokenStart < 0)
        {
            return;
        }
        var textBox = vm.MentionPopupIsForThread ? ThreadComposerBox : ComposerBox;
        var text = textBox.Text ?? "";
        var caret = Math.Clamp(textBox.CaretIndex, _mentionTokenStart, text.Length);
        if (_mentionTokenStart > text.Length)
        {
            _mentionTokenStart = -1;
            return;
        }

        textBox.Text = MentionTextHelper.ApplyMention(text, _mentionTokenStart, caret, username, out var newCaretIndex);
        textBox.CaretIndex = newCaretIndex;
        textBox.SelectionStart = newCaretIndex;
        textBox.SelectionEnd = newCaretIndex;
        _mentionTokenStart = -1;
    }

    /// <summary>
    /// Set while <see cref="PasteKeepingLinksAsync"/> hands a plain-text
    /// paste back to the TextBox, so <see cref="OnComposerPasting"/> lets
    /// that one through. TextBox.Paste raises PastingFromClipboard before it
    /// returns (checked 2026-12-15), so a flag around the call is enough.
    /// </summary>
    private bool _builtInPasteAllowed;

    /// <summary>
    /// Every paste into a composer — Ctrl+V, Shift+Insert and the right-click
    /// menu's Paste all go through TextBox.Paste, which raises this first —
    /// is taken over here: files or an image become attachments, and text
    /// keeps its links (see <see cref="PasteKeepingLinksAsync"/>). Until
    /// 0.29.2 only Ctrl+V was caught, so the menu and Shift+Insert pasted
    /// nothing at all from a screenshot or from files copied in the explorer.
    ///
    /// Avalonia's clipboard is asynchronous, and whether the paste is handled
    /// has to be decided now, before anything can be read. So every paste is
    /// taken over, and it finishes a moment later.
    ///
    /// A middle-click paste on Linux comes from the primary selection, not
    /// the clipboard: that one is left to the TextBox, as before.
    /// </summary>
    private void OnComposerPasting(object? sender, RoutedEventArgs e)
    {
        if (_builtInPasteAllowed
            || sender is not TextBox textBox
            || e is not PastingFromClipboardEventArgs { Clipboard: { } clipboard }
            || !ReferenceEquals(clipboard, Clipboard))
        {
            return;
        }
        e.Handled = true;
        _ = PasteAsync(clipboard, textBox);
    }

    /// <summary>
    /// Files or an image on the clipboard become attachments of that
    /// composer, exactly as if picked with its paperclip; anything else is
    /// pasted as text.
    /// </summary>
    private async Task PasteAsync(Avalonia.Input.Platform.IClipboard clipboard, TextBox textBox)
    {
        if (DataContext is MainViewModel vm)
        {
            IReadOnlyList<string> paths = [];
            try
            {
                paths = await ClipboardAttachments.TryReadAsFilesAsync(clipboard);
            }
            catch (Exception ex)
            {
                Diagnostics.CrashLogger.Write("paste: reading files or an image from the clipboard failed", ex);
            }

            if (paths.Count > 0)
            {
                try
                {
                    await vm.AttachPastedFilesAsync(paths, isThread: textBox == ThreadComposerBox);
                }
                finally
                {
                    ClipboardAttachments.DeleteTemporaryImages(paths);
                }
                return;
            }
        }

        await PasteKeepingLinksAsync(clipboard, textBox);
    }

    /// <summary>Only files can be dropped; the cursor says so (a "forbidden" sign) for anything else, such as selected text.</summary>
    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        var isFiles = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = isFiles ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        var overThread = isFiles && IsOverOpenThread(e);
        SetDropHighlight(ThreadComposerFrame, overThread);
        SetDropHighlight(ComposerFrame, isFiles && !overThread);
    }

    private void HideDropFrames()
    {
        SetDropHighlight(ThreadComposerFrame, false);
        SetDropHighlight(ComposerFrame, false);
    }

    /// <summary>The composer that will receive the dragged files outlines itself in the accent colour (the "drop-target" style in the XAML).</summary>
    private static void SetDropHighlight(Border composer, bool on) => composer.Classes.Set("drop-target", on);

    private const double ThreadPanelWidth = 320;
    private static readonly TimeSpan ThreadSlideDuration = TimeSpan.FromMilliseconds(220);

    private double _threadSlideFrom;
    private double _threadSlideTo;
    private long _threadSlideStart;
    private bool _threadSlideRunning;

    /// <summary>
    /// Opens or closes the thread panel by growing or shrinking its width a
    /// little on every frame, so the conversation beside it is pushed over
    /// rather than jumping. Driven by hand, one frame at a time, instead of
    /// an Avalonia transition: a transition briefly reports the target width
    /// before animating, which would hide the panel the moment it starts to
    /// close. Asking again mid-slide simply turns it around from where it is.
    /// </summary>
    private void SlideThreadPanel(bool open)
    {
        // Performance mode: no slide, the panel is simply there or gone.
        // Ending the slide here also lets a running one stop at its next
        // frame without ever putting the panel back.
        if (DataContext is MainViewModel { Settings.PerformanceMode: true })
        {
            _threadSlideTo = open ? ThreadPanelWidth : 0;
            _threadSlideStart = 0;
            _threadSlideFrom = _threadSlideTo;
            ThreadPanel.Width = _threadSlideTo;
            ThreadPanel.IsVisible = open;
            HeaderCaptionReserve.IsVisible = !open;
            return;
        }

        _threadSlideFrom = ThreadPanel.Width;
        _threadSlideTo = open ? ThreadPanelWidth : 0;
        _threadSlideStart = System.Diagnostics.Stopwatch.GetTimestamp();
        if (open)
        {
            ThreadPanel.IsVisible = true;
        }
        if (!_threadSlideRunning)
        {
            _threadSlideRunning = true;
            RequestAnimationFrame(OnThreadSlideFrame);
        }
    }

    private void OnThreadSlideFrame(TimeSpan _)
    {
        var progress = Math.Min(1.0,
            System.Diagnostics.Stopwatch.GetElapsedTime(_threadSlideStart) / ThreadSlideDuration);
        // Fast at first, settling gently into place (cubic ease-out).
        var eased = 1 - Math.Pow(1 - progress, 3);
        ThreadPanel.Width = _threadSlideFrom + (_threadSlideTo - _threadSlideFrom) * eased;
        // The channel header leaves room for the window's buttons until the
        // thread header is fully there to sit under them.
        HeaderCaptionReserve.IsVisible = ThreadPanel.Width < ThreadPanelWidth;

        if (progress < 1)
        {
            RequestAnimationFrame(OnThreadSlideFrame);
            return;
        }
        _threadSlideRunning = false;
        if (_threadSlideTo == 0)
        {
            ThreadPanel.IsVisible = false;
        }
    }

    private bool IsOverOpenThread(DragEventArgs e) =>
        DataContext is MainViewModel { IsThreadOpen: true }
        && e.GetPosition(ThreadPanel) is { X: >= 0, Y: >= 0 } p
        && p.X <= ThreadPanel.Bounds.Width && p.Y <= ThreadPanel.Bounds.Height;

    /// <summary>
    /// Files dropped anywhere on the window become attachments of the thread
    /// reply when they land on the open thread panel, of the channel's
    /// composer everywhere else. Unlike a paperclip pick they are only noted:
    /// the upload waits for Send, since a drop can be a slip. Folders can't
    /// be attached and are skipped, like on paste.
    /// </summary>
    private void OnFilesDropped(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        HideDropFrames();
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var paths = (e.DataTransfer.TryGetFiles() ?? [])
            .OfType<IStorageFile>()
            .Select(f => f.TryGetLocalPath())
            .Where(path => path is not null)
            .Select(path => path!)
            .ToList();
        if (paths.Count == 0)
        {
            return;
        }

        vm.NoteDroppedFiles(paths, IsOverOpenThread(e));
    }

    /// <summary>
    /// A plain paste only ever gets the clipboard's plain-text slot, but
    /// copying a hyperlinked phrase (e.g. "click here" from a web page or an
    /// email) commonly puts just that visible text there — the actual URL
    /// only exists in the clipboard's HTML slot, as the anchor's href, and
    /// would otherwise be silently lost, needing a second paste-and-send
    /// just for the link. This recovers it: if the clipboard's HTML content
    /// has a link, this pastes Markdown "[text](url)" instead of just "text"
    /// (or the bare url if the two are already the same) — Mattermost
    /// renders that as just "text", clickable, same as the original.
    /// Anything without a link in it is the TextBox's own ordinary paste —
    /// this only ever adds information, never removes any.
    /// </summary>
    private async Task PasteKeepingLinksAsync(Avalonia.Input.Platform.IClipboard clipboard, TextBox textBox)
    {
        string? withLinks = null;
        try
        {
            withLinks = await LinkAwarePaste.TryReadTextWithLinksAsync(clipboard);
        }
        catch (Exception ex)
        {
            // Clipboard access can transiently fail (another app briefly
            // holding it, an unexpected format) — the plain paste below still happens.
            Diagnostics.CrashLogger.Write("paste: reading the HTML clipboard failed", ex);
        }

        if (withLinks is null)
        {
            _builtInPasteAllowed = true;
            try
            {
                textBox.Paste();
            }
            finally
            {
                _builtInPasteAllowed = false;
            }
            return;
        }
        InsertTextAtCaret(textBox, withLinks);
    }

    private static void InsertTextAtCaret(TextBox textBox, string text)
    {
        var currentText = textBox.Text ?? "";
        var start = Math.Clamp(Math.Min(textBox.SelectionStart, textBox.SelectionEnd), 0, currentText.Length);
        var end = Math.Clamp(Math.Max(textBox.SelectionStart, textBox.SelectionEnd), 0, currentText.Length);
        textBox.Text = currentText[..start] + text + currentText[end..];
        textBox.CaretIndex = start + text.Length;
        textBox.SelectionStart = textBox.CaretIndex;
        textBox.SelectionEnd = textBox.CaretIndex;
    }

    /// <summary>A click or key press while flagged as background — see the note where it's wired up.</summary>
    private void AssumeForegroundOnInput()
    {
        if (DataContext is MainViewModel { WindowIsInForeground: false } vm && WindowState != WindowState.Minimized)
        {
            CrashLogger.Write("badges", $"input in the window while it was flagged as background (IsActive={IsActive}) — treating it as foreground");
            vm.WindowIsInForeground = true;
        }
    }

    /// <summary>Tells the ViewModel whether the user can actually see the window right now — see MainViewModel.WindowIsInForeground.</summary>
    private void RefreshForegroundState(bool? isActive = null)
    {
        if (DataContext is MainViewModel vm)
        {
            var inForeground = (isActive ?? IsActive) && WindowState != WindowState.Minimized;
            vm.WindowIsInForeground = inForeground;
            // Only minimised, not merely behind another window: a GIF on a
            // second screen can be watched without the window having focus.
            if (WindowState == WindowState.Minimized || !IsVisible)
            {
                vm.StopGifPlayback();
            }
            if (inForeground)
            {
                _pendingMemoryTrim?.Cancel();
                _pendingMemoryTrim = null;
            }
            else
            {
                ScheduleMemoryTrim();
            }
        }
    }

    private CancellationTokenSource? _pendingMemoryTrim;
    private DateTime _lastMemoryTrimAt = DateTime.MinValue;

    /// <summary>How long the window has to stay out of sight before its memory is worth reclaiming.</summary>
    private static readonly TimeSpan MemoryTrimDelay = TimeSpan.FromSeconds(20);

    /// <summary>And how rarely that is worth doing at all, however often the window comes and goes.</summary>
    private static readonly TimeSpan MemoryTrimInterval = TimeSpan.FromMinutes(5);

    /// <summary>Below this much allocated since the previous collection, there is too little garbage to be worth one.</summary>
    private const long MemoryTrimMinimumAllocated = 16 * 1024 * 1024;

    private long _allocatedAtLastMemoryTrim;

    /// <summary>
    /// Hands the garbage collector's spare room back to Windows once the
    /// window has been out of sight for a while.
    ///
    /// Left alone, the collector keeps whatever it has grown to: measured
    /// after a morning's use, 119 MB was committed to hold 48 MB of live
    /// objects, 25 MB of it holes in the large-object heap left by the JSON
    /// the Rust core answers with — strings big enough to land there, and
    /// never compacted, because nothing short of this asks for it. That is
    /// most of the difference between what the app needs and what Task
    /// Manager shows.
    ///
    /// The delay and the interval are what keep the cure from being worse
    /// than the disease. A compacting collection of the whole heap stops the
    /// interface for a few milliseconds, and this is reached from
    /// Deactivated — which fires every time the window loses focus, so
    /// glancing at a browser and coming back would otherwise pay for one
    /// each time, the pause landing exactly as the user returns. Waiting
    /// twenty seconds means only a window genuinely left alone is collected,
    /// and the cancellation above means coming back calls it off.
    ///
    /// It then repeats for as long as the window stays out of sight. Messages
    /// keep arriving in the tray, and the garbage with them: after a quarter
    /// of an hour mostly out of sight, with one collection on the way out,
    /// the app was measured at 142 MB, and at 94 MB straight after a full
    /// collection — 32 MB of it live objects. A window
    /// hidden within the interval of the previous collection waits out the
    /// rest of it rather than being skipped — skipping left a whole afternoon
    /// in the tray uncollected. A round that finds too little allocated since
    /// the last one to be worth a pause does nothing.
    /// </summary>
    private void ScheduleMemoryTrim()
    {
        if (_pendingMemoryTrim is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _pendingMemoryTrim = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var untilDue = MemoryTrimInterval - (DateTime.UtcNow - _lastMemoryTrimAt);
                    await Task.Delay(untilDue > MemoryTrimDelay ? untilDue : MemoryTrimDelay, cts.Token);

                    _lastMemoryTrimAt = DateTime.UtcNow;
                    var allocated = GC.GetTotalAllocatedBytes();
                    if (allocated - _allocatedAtLastMemoryTrim < MemoryTrimMinimumAllocated)
                    {
                        continue;
                    }
                    _allocatedAtLastMemoryTrim = allocated;

                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                        System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void ShowDesktopNotification(DesktopNotification notification)
    {
        if (_notifier is null)
        {
            return;
        }
        _notifier.Show(notification);
    }

    /// <summary>Clicking a notification brings the window to front and jumps straight to its message.</summary>
    private void OnNotificationClicked(object? sender, DesktopNotification clicked)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }
        WindowState = WindowState.Normal;
        Activate();
        // From another saved server: that server's window opens, at the message.
        if (clicked.AccountId.Length > 0 && clicked.AccountId != vm.AccountId)
        {
            if (Desktop is { } desktop
                && SessionStore.LoadAll().Servers.FirstOrDefault(s => s.AccountId == clicked.AccountId) is { } session)
            {
                vm.Detach();
                RememberPlacement();
                SessionStore.SetActive(session.AccountId);
                App.ShowMainWindow(desktop, this, session, jumpTo: (clicked.ChannelId, clicked.PostId));
            }
            return;
        }
        _ = vm.JumpToMessageAsync(clicked.ChannelId, clicked.PostId);
    }

    /// <summary>Opens the native file picker (multi-select) for a composer's paperclip button — the ViewModel's own PickFilesAsync callback.</summary>
    private async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return [];
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.S.AttachFilesDialogTitle,
            AllowMultiple = true,
        });

        return files
            .Select(f => f.TryGetLocalPath())
            .Where(path => path is not null)
            .Select(path => path!)
            .ToList();
    }

    /// <summary>
    /// Opens the native "save as" dialog for an attachment's download button —
    /// the ViewModel's own PickSavePathAsync callback. Starts in the user's
    /// Downloads folder, with the attachment's name filled in. That name is
    /// whatever its sender's system allowed ("Bilan: T3?.pdf"), so what this
    /// one refuses in a file name becomes underscores first, or the dialog
    /// would reject its own suggestion.
    /// </summary>
    private async Task<string?> PickSavePathAsync(string fileName)
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return null;
        }

        var suggested = string.Join("_", System.IO.Path.GetFileName(fileName).Split(System.IO.Path.GetInvalidFileNameChars()));
        var extension = System.IO.Path.GetExtension(suggested).TrimStart('.');
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.S.SaveAttachmentDialogTitle,
            SuggestedFileName = suggested,
            DefaultExtension = extension.Length > 0 ? extension : null,
            SuggestedStartLocation = await topLevel.StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads),
        });

        return file?.TryGetLocalPath();
    }

    /// <summary>Holds the message a jump aimed at in the middle of the conversation while the rows around it settle (see JumpTargetHolder).</summary>
    private JumpTargetHolder? _jumpTarget;
    private BottomFollower? _messagesFollower;
    private BottomFollower? _threadFollower;

    /// <summary>
    /// Scrolls a specific message row into view (centered) after a "jump to
    /// this message" from a search result, a link or a pin — the row may be
    /// anywhere in the currently painted list, not necessarily at the end.
    /// </summary>
    private void ScrollToMessage(string postId)
    {
        if (DataContext is not MainViewModel vm || vm.Messages.FirstOrDefault(m => m.Id == postId) is not { } target)
        {
            return;
        }
        _jumpTarget?.Hold(target);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainViewModel vm)
        {
            return;
        }
        e.Handled = true;
        vm.RunSearchCommand.Execute(null);
    }

    /// <summary>Ctrl+K, as in Mattermost's own client: jump to the sidebar filter box from anywhere.</summary>
    private void OnWindowShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.K || e.KeyModifiers != KeyModifiers.Control)
        {
            return;
        }
        e.Handled = true;
        SidebarFilterBox.Focus();
        SidebarFilterBox.SelectAll();
    }

    private void OnSidebarFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                vm.OpenFirstSidebarMatchCommand.Execute(null);
                ComposerBox.Focus();
                break;
            case Key.Escape:
                e.Handled = true;
                vm.SidebarFilter = "";
                ComposerBox.Focus();
                break;
        }
    }

    private void OnClearSidebarFilterClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SidebarFilter = "";
        }
        SidebarFilterBox.Focus();
    }

    private void OnRenameChannelKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.CancelRenameChannelCommand.Execute(null);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            vm.ConfirmRenameChannelCommand.Execute(null);
        }
    }

    private void OnEmojiSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.CloseEmojiPickerCommand.Execute(null);
        }
        else if (e.Key == Key.Enter)
        {
            // A search box where Enter does nothing reads as broken: typing
            // "tada" and pressing Enter should take the obvious match.
            e.Handled = true;
            vm.PickFirstEmojiResultCommand.Execute(null);
        }
    }

    /// <summary>
    /// Types a picked emoji into a composer at the caret rather than tacking
    /// it onto the end — the picker is often opened mid-sentence, and landing
    /// the emoji somewhere else would mean going back to move it. It gets a
    /// space in front when it would otherwise run into the previous word, and
    /// one after it so typing can carry straight on.
    /// </summary>
    private void InsertEmoji(string emoji, bool isThread)
    {
        var textBox = isThread ? ThreadComposerBox : ComposerBox;
        var text = textBox.Text ?? "";
        var caret = Math.Clamp(textBox.CaretIndex, 0, text.Length);

        var prefix = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
        var inserted = prefix + emoji + " ";

        textBox.Text = text[..caret] + inserted + text[caret..];

        var newCaret = caret + inserted.Length;
        textBox.CaretIndex = newCaret;
        textBox.SelectionStart = newCaret;
        textBox.SelectionEnd = newCaret;
        textBox.Focus();
    }

    /// <summary>
    /// Marks a channel drag as handled: the event would otherwise bubble on
    /// to the window's file-drop handler, which refuses anything that isn't
    /// a file and would overwrite the Move with None — the cursor then shows
    /// "forbidden" and the drop never arrives. Anything else (files) is left
    /// alone for the window to deal with.
    /// </summary>
    private static void OnZoneDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(ChannelDragFormat))
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void OnFavoritesDragOver(object? sender, DragEventArgs e)
    {
        OnZoneDragOver(sender, e);
        if (e.Handled)
        {
            UpdateFavoritesDropTarget(e);
        }
    }

    private void OnRegularZoneDragOver(object? sender, DragEventArgs e)
    {
        OnZoneDragOver(sender, e);
        ClearDropIndicator();
    }

    /// <summary>
    /// Puts the dropped row at the place the line showed: a row not yet in
    /// Favoris is favorited first (on the server), then moved there; one
    /// already in it is only moved. Without a line (empty list) it simply
    /// goes at the end.
    /// </summary>
    private async void OnFavoritesDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(ChannelDragFormat) is not string channelId || DataContext is not MainViewModel vm)
        {
            return;
        }
        e.Handled = true;

        var target = _dropTargetItem;
        var placeAfter = _dropPlaceAfter;
        ClearDropIndicator();

        // SetFavoriteAsync does nothing for a row that is already a favorite,
        // and on a failure the row isn't in Favoris, so the move is a no-op.
        await vm.SetFavoriteAsync(channelId, isFavorite: true);
        if (target is not null)
        {
            vm.ReorderFavorite(channelId, target.Id, placeAfter);
        }
    }

    private async void OnRegularZoneDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(ChannelDragFormat) is string channelId && DataContext is MainViewModel vm)
        {
            e.Handled = true;
            await vm.SetFavoriteAsync(channelId, isFavorite: false);
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);

    private const int DwmwaUseImmersiveDarkMode = 20;

    /// <summary>
    /// Tints the native title bar to match the active palette, so the
    /// window frame doesn't stay bright white above a dark app. Follows the
    /// app's own palette rather than Windows' setting: picking Sombre on a
    /// light desktop is a deliberate choice, and a light title bar on it
    /// would read as the glitch. Best-effort — an older Windows build
    /// without this DWM attribute just keeps the default title bar.
    /// </summary>
    internal static void ApplyTitleBarTheme(Window window)
    {
        // DWM is Windows' own window manager; elsewhere the title bar is the
        // desktop's to draw (see docs/PLATFORM_PORTABILITY.md).
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var useDark = ColorTokens.Theme.IsDark ? 1 : 0;
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
        }
        catch
        {
            // Cosmetic only — never worth crashing over.
        }
    }

    /// <summary>
    /// Mirrors the ViewModel's aggregate unread state onto the taskbar
    /// button's overlay badge — a numbered badge takes priority (mentions
    /// and DMs are the more important case), a plain dot otherwise, nothing
    /// when everything's read.
    /// </summary>
    private void UpdateTaskbarBadge(MainViewModel vm)
    {
        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        // Every saved server counts, the ones in the background too.
        var priority = vm.TotalPriorityUnreadCount + vm.OtherServersMentionCount;
        if (priority > 0)
        {
            Services.TaskbarBadge.Update(handle, Services.TaskbarBadgeKind.Number, priority);
        }
        else if (vm.HasUnreadRegularMessages || vm.OtherServersHaveUnread)
        {
            Services.TaskbarBadge.Update(handle, Services.TaskbarBadgeKind.Dot);
        }
        else
        {
            Services.TaskbarBadge.Update(handle, Services.TaskbarBadgeKind.None);
        }
    }

    /// <summary>
    /// Puts the window back where it was closed — but only if that place
    /// still exists. A position saved on a monitor that has since been
    /// unplugged (or an external screen the laptop is no longer docked to)
    /// would otherwise reopen the window off in coordinates with nothing to
    /// display them, where it cannot be seen, moved or closed. Anything that
    /// no longer overlaps an attached screen falls back to centring.
    /// </summary>
    private void RestoreWindowPlacement(MainViewModel vm)
    {
        var x = vm.Settings.WindowX;
        var y = vm.Settings.WindowY;

        if (!double.IsNaN(x) && !double.IsNaN(y) && IsOnAnAttachedScreen(x, y))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)x, (int)y);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (vm.Settings.WindowMaximised)
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>
    /// True when the window's title bar would land somewhere visible. Tests
    /// a band along the top edge rather than the whole window: a window
    /// mostly off-screen is still perfectly usable as long as its title bar
    /// can be grabbed, which is what a user would do to bring it back.
    /// </summary>
    private bool IsOnAnAttachedScreen(double x, double y)
    {
        var screens = Screens?.All;
        if (screens is null || screens.Count == 0)
        {
            return false;
        }

        const int TitleBarBand = 40;
        var titleBar = new PixelRect((int)x, (int)y, (int)Math.Max(1, Width), TitleBarBand);

        foreach (var screen in screens)
        {
            if (screen.WorkingArea.Intersects(titleBar))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// How close to the bottom still counts as "reading the end of the
    /// conversation". A few pixels of slack absorbs a partially-scrolled
    /// last row, which would otherwise leave the view stuck one message
    /// behind for good.
    /// </summary>
    private const double StickToBottomSlack = 24;

    /// <summary>
    /// Keeps the conversation pinned to the newest message when the reader
    /// is already there — otherwise an arriving message lands just below the
    /// visible area and has to be scrolled to by hand.
    ///
    /// The decision is made HERE, synchronously, and not in the posted
    /// callback below: the messages have been added to the collection but
    /// the layout pass has not run yet, so the scroller still reports the
    /// extent it had before they arrived. That is exactly the "was the
    /// reader at the bottom a moment ago?" question. Asking after layout
    /// would compare against an extent that already grew, and the answer
    /// would always be no.
    /// </summary>
    /// <summary>
    /// How far from the newest message counts as "reading back through the
    /// conversation". Roughly a message and a half: far enough that the
    /// button doesn't blink in and out while the last row is half-scrolled.
    /// </summary>
    private const double AwayFromTailThreshold = 120;

    /// <summary>
    /// How close to the top of the conversation, scrolling up, fetches the
    /// messages before: a few rows' worth, so they are usually in before the
    /// reader gets there.
    /// </summary>
    private const double LoadOlderThreshold = 600;

    private static double DistanceFromBottom(ScrollViewer scroller) =>
        scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;

    private static void FollowIfAtBottom(ScrollViewer scroller)
    {
        var distanceFromBottom = DistanceFromBottom(scroller);
        if (distanceFromBottom > StickToBottomSlack)
        {
            // Reading further up — leave the view where the reader put it.
            return;
        }

        // Posted so the new rows have been measured and laid out; scrolling
        // to the end before that would aim at the old, shorter extent.
        Dispatcher.UIThread.Post(() => scroller.ScrollToEnd(), DispatcherPriority.Background);
    }

    /// <summary>
    /// Reopens a fresh login screen (the remembered session is already cleared by the time this fires) and closes this window.
    /// After a session that ran out, the screen comes back with the server and account filled in and the reason stated.
    /// </summary>
    private void OnBackgroundNotification(object? sender, DesktopNotification notification) => ShowDesktopNotification(notification);

    /// <summary>
    /// Writes the window's size and place into the settings — on the way out,
    /// and before another server's window opens in its place, which reads
    /// them on its way in.
    /// </summary>
    public void RememberPlacement()
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        // Size and position are only meaningful in the normal state: a
        // maximised window reports the screen, and restoring THAT as a
        // normal window would leave no way to tell the two apart next
        // launch. The maximised flag carries that on its own, and the
        // stored size stays the one to un-maximise back to.
        vm.Settings.WindowMaximised = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            vm.Settings.WindowWidth = Width;
            vm.Settings.WindowHeight = Height;
            vm.Settings.WindowX = Position.X;
            vm.Settings.WindowY = Position.Y;
        }

        // Saved whatever the window state: a sidebar dragged wider while
        // maximised is still a deliberate preference.
        vm.Settings.SidebarWidth = AppGrid.ColumnDefinitions[0].ActualWidth;
    }

    private void PerformLogout(bool sessionExpired = false)
    {
        _settingsWindow?.Close();
        if (Desktop is not { } desktop || DataContext is not MainViewModel vm)
        {
            Close();
            return;
        }
        if (sessionExpired)
        {
            // The server stays saved: signing in again keeps its cache.
            RememberPlacement();
            App.ShowLoginWindow(desktop, Loc.S.ErrorSessionExpired, vm.SessionServerUrl, vm.SessionLoginId, vm.AccountId);
            Close();
        }
        else
        {
            App.ForgetServer(desktop, this, vm.AccountId);
        }
    }

    private static Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime? Desktop =>
        Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;

    /// <summary>Another saved server picked in the menu: shown, or its sign-in screen when its session ran out.</summary>
    private void OnSwitchServerRequested(ServerEntry entry)
    {
        if (Desktop is not { } desktop
            || SessionStore.LoadAll().Servers.FirstOrDefault(s => s.AccountId == entry.AccountId) is not { } session)
        {
            return;
        }
        if (entry.NeedsSignIn)
        {
            App.ShowSignInDialog(desktop, this, again: session);
        }
        else
        {
            App.SwitchTo(desktop, this, session);
        }
    }

    /// <summary>
    /// Opens the settings window, or brings it back to the front if it is
    /// already open — there is only ever one.
    /// </summary>
    private void ShowSettingsWindow(MainViewModel vm)
    {
        if (_settingsWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized)
            {
                open.WindowState = WindowState.Normal;
            }
            open.Activate();
            return;
        }

        // The screen this window is on, less room for the settings window's
        // own title bar: it opens centred over this one, so on that screen.
        Size? available = null;
        if (Screens.ScreenFromWindow(this) is { } screen)
        {
            var area = screen.WorkingArea.Size.ToSize(screen.Scaling);
            available = new Size(area.Width, Math.Max(0, area.Height - 40));
        }
        var window = new SettingsWindow(vm, available);
        // Forgotten before the flag drops, so the flag's handler doesn't
        // try to close a window that is already gone.
        window.Closed += (_, _) =>
        {
            _settingsWindow = null;
            vm.IsSettingsOpen = false;
        };
        _settingsWindow = window;
        window.Show(this);
    }

    /// <summary>Window.Resources entries bound via DynamicResource pick up the new palette live — see ThemeResources.</summary>
    private void ApplyThemeResources(MainViewModel vm) => ThemeResources.Apply(this, vm.Settings, isMainWindow: true);
}
