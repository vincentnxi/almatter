using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Almatter.App.Diagnostics;
using Almatter.App.Interop;
using Almatter.App.Localization;
using Almatter.App.Models;
using Almatter.App.Services;
using Almatter.App.ViewModels;
using Almatter.App.Views;

namespace Almatter.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Before any window, the login screen included, is built.
            Loc.Instance.SetLanguage(SettingsStore.Load().Language);
            ImeContextLeakGuard.Install();

            var stored = SessionStore.LoadActive();
            if (stored is not null)
            {
                ShowMainWindow(desktop, windowToClose: null, stored);
            }
            else
            {
                ShowLoginWindow(desktop);
            }

            // Launching Almatter again brings this copy's window forward.
            SingleInstance.StartListening(() => Dispatcher.UIThread.Post(() => BringToFront(desktop)));
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Shows whichever window is current (login or main), restored if it was
    /// minimised and given the focus.
    /// </summary>
    private static void BringToFront(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (desktop.MainWindow is not { } window)
        {
            return;
        }
        if (!window.IsVisible)
        {
            window.Show();
        }
        if (window.WindowState == WindowState.Minimized
            && !SingleInstance.RestoreWindow(window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero))
        {
            window.WindowState = WindowState.Normal;
        }
        window.Activate();
    }

    /// <summary>
    /// Shows a fresh login screen — used at startup with no remembered session, and again after logging out.
    /// <paramref name="sessionNotice"/> is set when the session ran out instead: the screen then already
    /// holds the server and account it was for, and says why it is here.
    /// <paramref name="accountId"/> is the saved server signing in again (its
    /// cache is kept); null for a new one. With other servers saved, the
    /// screen can be left for one of them.
    /// </summary>
    public static void ShowLoginWindow(
        IClassicDesktopStyleApplicationLifetime desktop,
        string? sessionNotice = null,
        string serverUrl = "",
        string loginId = "",
        string? accountId = null)
    {
        var others = SessionStore.LoadAll().Servers.Where(s => s.AccountId != accountId).ToList();
        var loginViewModel = new LoginViewModel(accountId ?? SessionStore.NewAccountId(), isAddingServer: others.Count > 0);
        if (sessionNotice is not null)
        {
            loginViewModel.ShowSessionNotice(sessionNotice, serverUrl, loginId);
        }
        var loginWindow = new LoginWindow(loginViewModel);

        loginViewModel.LoggedIn += (_, session) =>
        {
            ShowMainWindow(desktop, loginWindow, SaveSignedIn(session));
        };
        loginViewModel.Cancelled += (_, _) =>
        {
            SessionStore.SetActive(others[0].AccountId);
            ShowMainWindow(desktop, loginWindow, others[0]);
        };

        desktop.MainWindow = loginWindow;
        loginWindow.Show();
    }

    /// <summary>
    /// Saves a session just signed in, as the server the window shows. A
    /// server and user already saved under another account id keep that one
    /// (and its cache): the sign-in's own, just created, is deleted again.
    /// </summary>
    private static Session SaveSignedIn(Session session)
    {
        var duplicate = SessionStore.LoadAll().Servers.FirstOrDefault(s =>
            s.AccountId != session.AccountId
            && s.User.Id == session.User.Id
            && string.Equals(s.BaseUrl.TrimEnd('/'), session.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
        {
            _ = RemoveAccountDataAsync(session.AccountId);
            session = session with { AccountId = duplicate.AccountId };
        }
        SessionStore.Save(session, makeActive: true);
        AccountHub.Instance.ClearNeedsSignIn(session.AccountId);
        return session;
    }

    private static async Task RemoveAccountDataAsync(string accountId)
    {
        try
        {
            await MattermostService.RemoveAccountDataAsync(accountId);
        }
        catch (MattermostServiceException ex)
        {
            CrashLogger.Write("servers", $"could not delete a server's local data: {ex.Message}");
        }
    }

    /// <summary>
    /// The sign-in screen over the main window, to add a server or sign in
    /// again on one whose session ran out (<paramref name="again"/>). Leaving
    /// it changes nothing; a sign-in switches to that server.
    /// </summary>
    public static void ShowSignInDialog(IClassicDesktopStyleApplicationLifetime desktop, MainWindow owner, Session? again = null)
    {
        var accountId = again?.AccountId ?? SessionStore.NewAccountId();
        var viewModel = new LoginViewModel(accountId, isAddingServer: true);
        if (again is not null)
        {
            viewModel.ShowSessionNotice(Loc.S.ErrorSessionExpired, again.BaseUrl, again.User.Username);
        }
        var window = new LoginWindow(viewModel) { WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var signedIn = false;
        viewModel.LoggedIn += (_, session) =>
        {
            signedIn = true;
            var saved = SaveSignedIn(session);
            window.Close();
            SwitchTo(desktop, owner, saved);
        };
        viewModel.Cancelled += (_, _) => window.Close();
        window.Closed += (_, _) =>
        {
            // A new server's sign-in leaves a folder in the core even when it
            // failed; nothing of an existing server's is touched.
            if (!signedIn && again is null)
            {
                _ = RemoveAccountDataAsync(accountId);
            }
        };
        _ = window.ShowDialog(owner);
    }

    private static async Task LoadAsync(MainViewModel viewModel, (string ChannelId, string PostId)? jumpTo)
    {
        await viewModel.LoadAsync();
        if (jumpTo is { } target)
        {
            await viewModel.JumpToMessageAsync(target.ChannelId, target.PostId);
        }
    }

    /// <summary>
    /// Shows another saved server: the window on screen lets go of its own
    /// (which carries on in the background) and a new one opens in its place
    /// — the same size, at the same spot — from that server's cache.
    /// </summary>
    public static void SwitchTo(IClassicDesktopStyleApplicationLifetime desktop, MainWindow current, Session session)
    {
        if (current.DataContext is MainViewModel vm)
        {
            if (vm.AccountId == session.AccountId)
            {
                return;
            }
            vm.Detach();
        }
        current.RememberPlacement();
        SessionStore.SetActive(session.AccountId);
        ShowMainWindow(desktop, current, session);
    }

    /// <summary>
    /// Removes the server on screen — signed out of, forgotten, its local
    /// data deleted — and shows the next saved one, or the sign-in screen
    /// when it was the last.
    /// </summary>
    public static async Task RemoveServerAsync(IClassicDesktopStyleApplicationLifetime desktop, MainWindow current, MainViewModel vm)
    {
        await vm.SignOutForRemovalAsync();
        ForgetServer(desktop, current, vm.AccountId);
    }

    /// <summary>After a sign-out: the server goes from the saved ones, then on as for a removal.</summary>
    public static void ForgetServer(IClassicDesktopStyleApplicationLifetime desktop, MainWindow current, string accountId)
    {
        SessionStore.Remove(accountId);
        current.RememberPlacement();
        if (SessionStore.LoadActive() is { } next)
        {
            _ = RemoveAccountDataAsync(accountId);
            ShowMainWindow(desktop, current, next);
        }
        else
        {
            // The last one: its cache is kept for whoever signs in next, as
            // before several servers could be saved — the core empties it if
            // that is someone else.
            AccountHub.Instance.Activate("");
            ShowLoginWindow(desktop, accountId: accountId);
            current.Close();
        }
    }

    /// <summary>Opens the main window for an authenticated session — a fresh login or one just restored from disk — closing whatever window (if any) preceded it.</summary>
    /// <paramref name="jumpTo"/>: a message to open once loaded — a notification from this server, clicked while another was shown.
    public static void ShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop, Window? windowToClose, Session session, (string ChannelId, string PostId)? jumpTo = null)
    {
        try
        {
            AccountHub.Instance.Activate(session.AccountId);
            var mainViewModel = new MainViewModel(session);
            var mainWindow = new MainWindow { DataContext = mainViewModel };

            desktop.MainWindow = mainWindow;
            mainWindow.Show();
            windowToClose?.Close();

            _ = LoadAsync(mainViewModel, jumpTo);
        }
        catch (Exception ex)
        {
            // A failure here would otherwise close the only window and
            // silently exit the whole process with no explanation.
            CrashLogger.Write("Opening the main window", ex);
            if (windowToClose is null)
            {
                // This was a restored session at startup, with no login
                // window to fall back to — forget it and show a normal
                // login instead of leaving the app with no window at all.
                SessionStore.Remove(session.AccountId);
                ShowLoginWindow(desktop, accountId: session.AccountId);
            }
        }
    }
}
