using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Almatter.App.Services;
using Almatter.App.ViewModels;

namespace Almatter.App.Views;

/// <summary>
/// How the window takes on a server's view model and lets go of it again.
///
/// The main window lives as long as the app shows a server: switching to
/// another saved server gives it that server's view model instead of opening
/// a new window. A new window would be placed and sized afresh by the
/// system — on Linux the window manager decides, and the window moved or
/// changed size on every switch. Keeping the window keeps its size, place,
/// maximised or snapped state, and its taskbar entry, on every OS.
///
/// Everything the window hooks onto a view model is recorded as it is hooked
/// and undone before the next one comes in: the server left behind carries
/// on in the background (see AccountHub), and nothing it still raises may
/// reach this window — a late "session expired" from the old server would
/// otherwise sign the user out of the new one.
/// </summary>
public partial class MainWindow
{
    private MainViewModel? _attached;
    private readonly List<Action> _detachFromViewModel = new();

    /// <summary>The saved size and place are applied once, when the window opens — never on a server switch, which keeps the window as the user has it.</summary>
    private bool _placementRestored;

    /// <summary>The state to come back to from minimised: normal or maximised.</summary>
    private WindowState _stateBeforeMinimise = WindowState.Normal;

    private ReadingPositionKeeper _readingPosition;

    private void Watch(Action<EventHandler> add, Action<EventHandler> remove, EventHandler handler)
    {
        add(handler);
        _detachFromViewModel.Add(() => remove(handler));
    }

    private void Watch<T>(Action<EventHandler<T>> add, Action<EventHandler<T>> remove, EventHandler<T> handler)
    {
        add(handler);
        _detachFromViewModel.Add(() => remove(handler));
    }

    private void WatchProperties(INotifyPropertyChanged source, PropertyChangedEventHandler handler)
    {
        source.PropertyChanged += handler;
        _detachFromViewModel.Add(() => source.PropertyChanged -= handler);
    }

    /// <summary>Undoes everything AttachViewModel hooked onto the view model shown until now.</summary>
    private void DetachViewModel()
    {
        foreach (var undo in _detachFromViewModel)
        {
            undo();
        }
        _detachFromViewModel.Clear();

        if (_attached is { } old)
        {
            old.PickFilesAsync = null;
            old.PickSavePathAsync = null;
            _attached = null;
        }
    }

    private void AttachViewModel(MainViewModel? vm)
    {
        if (ReferenceEquals(vm, _attached))
        {
            return;
        }
        var switching = _attached is not null;
        DetachViewModel();
        if (vm is null)
        {
            return;
        }
        _attached = vm;

        if (!_placementRestored)
        {
            _placementRestored = true;
            Width = vm.Settings.WindowWidth;
            Height = vm.Settings.WindowHeight;
            RestoreWindowPlacement(vm);

            // Clamped rather than trusted: a settings.json edited by hand, or
            // written by a build whose bounds differed, shouldn't be able to
            // start the app with a 12px or a 2000px sidebar.
            var sidebarColumn = AppGrid.ColumnDefinitions[0];
            sidebarColumn.Width = new GridLength(
                Math.Clamp(vm.Settings.SidebarWidth, sidebarColumn.MinWidth, sidebarColumn.MaxWidth));
        }

        if (switching)
        {
            ResetForAnotherServer(vm);
        }

        NotificationIdentity.Sync();

        ApplyThemeResources(vm);
        if (IsVisible)
        {
            // Before the window is open there is no native title bar yet:
            // Opened paints it then.
            ApplyTitleBarTheme(this);
        }
        Watch(h => vm.ThemeResourcesChanged += h, h => vm.ThemeResourcesChanged -= h, (_, _) =>
        {
            ApplyThemeResources(vm);
            ApplyTitleBarTheme(this);
        });
        // Windows flipping light/dark while the app runs: under the
        // "Système" preference this re-resolves the whole palette (which
        // raises ThemeResourcesChanged, repainting everything including the
        // title bar); under an explicit choice it does nothing. The platform
        // settings outlive the window: a handler left on them would keep a
        // view model — image caches and all — alive for good.
        if (Avalonia.Application.Current?.PlatformSettings is { } platformSettings)
        {
            Watch<Avalonia.Platform.PlatformColorValues>(
                h => platformSettings.ColorValuesChanged += h,
                h => platformSettings.ColorValuesChanged -= h,
                (_, _) => vm.RefreshSystemTheme());
        }

        Watch(h => vm.SettingsRequested += h, h => vm.SettingsRequested -= h, (_, _) => ShowSettingsWindow(vm));

        // The thread panel slides in and out rather than popping. A thread
        // already open when the window gets its view model shows at once:
        // there is nothing for the eye to follow yet.
        if (vm.IsThreadOpen)
        {
            SetThreadPanelAtOnce(open: true);
        }

        WatchProperties(vm, (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsThreadOpen))
            {
                SlideThreadPanel(vm.IsThreadOpen);
            }
            // CloseSettingsCommand (Escape in the settings window).
            else if (e.PropertyName == nameof(MainViewModel.IsSettingsOpen) && !vm.IsSettingsOpen)
            {
                _settingsWindow?.Close();
            }

            // Opening any of the find-something panels drops the caret
            // straight into its box — otherwise it's an extra click before
            // typing does anything. Posted at Background priority so the
            // panel has actually been laid out (it's collapsed until the
            // property flips) by the time focus is set.
            TextBox? box = e.PropertyName switch
            {
                nameof(MainViewModel.IsSearchOpen) when vm.IsSearchOpen => SearchBox,
                nameof(MainViewModel.IsBrowseChannelsOpen) when vm.IsBrowseChannelsOpen => BrowseChannelsBox,
                nameof(MainViewModel.IsNewConversationOpen) when vm.IsNewConversationOpen => NewConversationBox,
                nameof(MainViewModel.IsRenameChannelOpen) when vm.IsRenameChannelOpen => RenameChannelBox,

                // Closing the emoji picker hands the caret back to the
                // composer. Not cosmetic: the picker took focus into its
                // search box, and on close focus would otherwise settle on
                // whatever comes next in the tree — landing inside the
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
        });

        Watch(h => vm.LoggedOut += h, h => vm.LoggedOut -= h, (_, _) => PerformLogout());
        Watch<Models.ServerEntry>(h => vm.SwitchServerRequested += h, h => vm.SwitchServerRequested -= h,
            (_, entry) => OnSwitchServerRequested(entry));
        Watch(h => vm.AddServerRequested += h, h => vm.AddServerRequested -= h, (_, _) =>
        {
            if (Desktop is { } desktop)
            {
                App.ShowSignInDialog(desktop, this);
            }
        });
        Watch(h => vm.RemoveServerRequested += h, h => vm.RemoveServerRequested -= h, async (_, _) =>
        {
            _settingsWindow?.Close();
            if (Desktop is { } desktop)
            {
                await App.RemoveServerAsync(desktop, this, vm);
            }
        });
        Watch(h => vm.SessionExpired += h, h => vm.SessionExpired -= h, (_, _) => PerformLogout(sessionExpired: true));
        // The installer is running: closing every window quits the app
        // (settings saved on the way, as on any close), and the installer
        // starts it again once the files are replaced.
        Watch(h => vm.QuitForUpdateRequested += h, h => vm.QuitForUpdateRequested -= h, (_, _) =>
        {
            _settingsWindow?.Close();
            Close();
        });

        Watch(h => vm.MessageRowsChanging += h, h => vm.MessageRowsChanging -= h, (_, _) => _readingPosition.Capture());

        Watch(h => vm.ScrollMessagesToEndRequested += h, h => vm.ScrollMessagesToEndRequested -= h, (_, _) =>
        {
            // Back to the newest message on purpose: a jump still holding an
            // older one in the middle would pull the view straight back.
            _jumpTarget?.Release();
            Dispatcher.UIThread.Post(() => MessagesScroller.ScrollToEnd(), DispatcherPriority.Background);
        });

        Watch<string>(h => vm.ScrollToMessageRequested += h, h => vm.ScrollToMessageRequested -= h, (_, postId) =>
            Dispatcher.UIThread.Post(() => ScrollToMessage(postId), DispatcherPriority.Background));

        Watch(h => vm.MessagesAppended += h, h => vm.MessagesAppended -= h, (_, _) => FollowIfAtBottom(MessagesScroller));

        Watch<string>(h => vm.CopyTextRequested += h, h => vm.CopyTextRequested -= h, async (_, text) =>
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
        });

        // Drives the floating "back to the latest message" button. Also
        // covers the content growing underneath a reader who has scrolled
        // up, since that changes the extent and raises this too.
        Watch<ScrollChangedEventArgs>(h => MessagesScroller.ScrollChanged += h, h => MessagesScroller.ScrollChanged -= h, (_, e) =>
        {
            vm.IsAwayFromLiveTail = DistanceFromBottom(MessagesScroller) > AwayFromTailThreshold;
            // Scrolling up near the top fetches the messages before. Only on
            // a move upwards: a list just rebuilt starts at the top for a
            // moment before it is sent to its end.
            if (e.OffsetDelta.Y < 0 && MessagesScroller.Offset.Y < LoadOlderThreshold)
            {
                _ = vm.LoadOlderMessagesAsync();
            }
        });
        Watch(h => vm.ThreadRepliesAppended += h, h => vm.ThreadRepliesAppended -= h, (_, _) => FollowIfAtBottom(ThreadScroller));

        // Images are decoded for the screen's physical pixels; follow the
        // window when it moves to a monitor with a different scale.
        vm.DisplayScaling = RenderScaling;
        Watch(h => ScalingChanged += h, h => ScalingChanged -= h, (_, _) => vm.DisplayScaling = RenderScaling);

        Watch<Models.DesktopNotification>(h => vm.NotificationReceived += h, h => vm.NotificationReceived -= h, (_, notification) =>
            Dispatcher.UIThread.Post(() => ShowDesktopNotification(notification)));

        // The window events only fire on a *change*; a window restored behind
        // another app, or started minimised, would otherwise begin life
        // wrongly counted as being in front of the user. On a switch, the
        // new server's view model has to learn it is in front.
        RefreshForegroundState();

        Watch(h => vm.UnreadBadgeStateChanged += h, h => vm.UnreadBadgeStateChanged -= h, (_, _) =>
            Dispatcher.UIThread.Post(() => UpdateTaskbarBadge(vm)));
        UpdateTaskbarBadge(vm);

        // ComposeText has just been loaded with the message to edit — focus
        // the composer and put the caret at the end so the user can start
        // adjusting the text immediately. Selecting a channel/DM, or opening
        // a thread, drops the caret straight into the relevant composer too.
        Watch(h => vm.EditComposerRequested += h, h => vm.EditComposerRequested -= h, (_, _) => FocusComposer(ComposerBox));
        Watch(h => vm.ComposerFocusRequested += h, h => vm.ComposerFocusRequested -= h, (_, _) => FocusComposer(ComposerBox));
        Watch(h => vm.ThreadComposerFocusRequested += h, h => vm.ThreadComposerFocusRequested -= h, (_, _) => FocusComposer(ThreadComposerBox));

        // The ViewModel knows what to type but not where the caret is — that
        // only exists on the TextBox, which lives here.
        Watch<(string Text, bool IsThread)>(h => vm.EmojiInsertRequested += h, h => vm.EmojiInsertRequested -= h, (_, request) =>
            Dispatcher.UIThread.Post(() => InsertEmoji(request.Text, request.IsThread), DispatcherPriority.Background));

        // Opening the picker should leave the keyboard usable: start typing
        // to filter, Enter to take the first match.
        Watch(h => vm.EmojiSearchFocusRequested += h, h => vm.EmojiSearchFocusRequested -= h, (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                EmojiSearchBox.Focus();
                EmojiSearchBox.CaretIndex = 0;
            }, DispatcherPriority.Background));

        // The ViewModel only knows which username was picked — replacing the
        // "@partial" token with it needs the composer's actual caret/text,
        // which lives here, not on the ViewModel.
        Watch<string>(h => vm.MentionSuggestionAccepted += h, h => vm.MentionSuggestionAccepted -= h, (_, username) =>
            Dispatcher.UIThread.Post(() => ApplyMentionSuggestion(username, vm)));

        // The ViewModel can't reach IStorageProvider itself — it's tied to
        // this window (TopLevel), not the DataContext.
        vm.PickFilesAsync = PickFilesAsync;
        vm.PickSavePathAsync = PickSavePathAsync;
    }

    private static void FocusComposer(TextBox box) => Dispatcher.UIThread.Post(() =>
    {
        box.Focus();
        box.CaretIndex = box.Text?.Length ?? 0;
    }, DispatcherPriority.Background);

    /// <summary>
    /// What belongs to the window rather than to a server, put back as a
    /// fresh window would have it before another server's view model comes
    /// in: the settings window (built on the old view model), the thread
    /// panel, scroll holds, drag-and-drop marks and the header bubble's timer.
    /// Rows of the old server held here would also keep its view model alive.
    /// </summary>
    private void ResetForAnotherServer(MainViewModel vm)
    {
        _settingsWindow?.Close();
        _channelHeaderHoverTimer?.Stop();
        _readingPosition.Cancel();
        _jumpTarget?.Release();
        _messagesFollower?.Release();
        _threadFollower?.Release();
        ClearDropIndicator();
        HideDropFrames();
        _dragStartArgs = null;
        _dragStartPoint = null;
        _dragCandidateItem = null;
        _draggedItem = null;
        _mentionTokenStart = -1;
        SetThreadPanelAtOnce(open: vm.IsThreadOpen);
    }
}
