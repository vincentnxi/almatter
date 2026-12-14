using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Almatter.App.Services;

/// <summary>
/// Desktop notifications for mentions, with a way to hear that one was clicked.
///
/// There is no cross-platform API for this — Avalonia has none, and each OS
/// does it differently — so the window talks to this interface and each
/// platform gets its own implementation: Windows and Linux so far. Elsewhere
/// <see cref="Create"/> returns a notifier that does nothing, and the app runs
/// the same, just without desktop notifications. See
/// docs/PLATFORM_PORTABILITY.md.
/// </summary>
internal interface IDesktopNotifier : IDisposable
{
    /// <summary>
    /// A notification was clicked; the argument is the one that was. On
    /// Windows only the most recent can be; on Linux any still in the
    /// desktop's list. Raised on the UI thread, once per notification.
    /// </summary>
    event EventHandler<Models.DesktopNotification>? Clicked;

    /// <summary>
    /// A personal notification — aimed at this user, not just a message in
    /// one of their channels — has to stand out from the rest. No
    /// notification system lets an app colour the notification or its text,
    /// so it gets a 🔔 in front of its title (emoji are drawn in colour) and
    /// a green pastille on the person's picture (see RoundAvatar). Whether it
    /// makes a sound is the caller's call: by default only personal ones do,
    /// unless the user asked for a sound on every message.
    ///
    /// The picture is the person's cached profile picture, else their
    /// initials on their avatar colour, as in the app.
    /// </summary>
    void Show(Models.DesktopNotification notification);

    /// <summary>Redraws the notification-area icon from an .ico file (see AppIcon). Null or unreadable keeps the current one.</summary>
    void SetIcon(string? iconPath);
}

internal static class DesktopNotifier
{
    public static IDesktopNotifier Create(Window window, string? iconPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return new WindowsTrayNotifier(window, iconPath);
            }
            catch (Exception ex)
            {
                Diagnostics.CrashLogger.Write("notifications: tray icon unavailable", ex);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            // Connects on the first notification, so nothing here can fail.
            return new LinuxDesktopNotifier();
        }
        return new NoDesktopNotifier();
    }

    private sealed class NoDesktopNotifier : IDesktopNotifier
    {
        public event EventHandler<Models.DesktopNotification>? Clicked { add { } remove { } }
        public void Show(Models.DesktopNotification notification) { }
        public void SetIcon(string? iconPath) { }
        public void Dispose() { }
    }
}

/// <summary>
/// A notification-area icon and its balloon, through the Windows shell's own
/// Shell_NotifyIcon — the same call System.Windows.Forms.NotifyIcon makes
/// internally. Using it directly is what lets the app drop Windows Forms
/// altogether: loading WinForms for this one icon cost about 13 MB of memory,
/// and it doesn't exist on Linux or macOS anyway. On Windows 10 and 11 the
/// balloon is shown as a regular toast notification.
///
/// Clicks come back as a window message, received through Avalonia's hook
/// on the main window's message procedure — no hidden window of our own.
/// Plain DllImport with marshalled structs; no unsafe code.
/// </summary>
internal sealed class WindowsTrayNotifier : IDesktopNotifier
{
    private const int IconId = 1;

    /// <summary>The message the shell sends back for this icon. Anything in the WM_APP range is ours to choose.</summary>
    private const uint CallbackMessage = 0x8000 + 0x4D;   // WM_APP + 'M'

    private const int NIM_ADD = 0x0;
    private const int NIM_MODIFY = 0x1;
    private const int NIM_DELETE = 0x2;
    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;
    private const int NIF_INFO = 0x10;
    private const int NIIF_INFO = 0x01;
    private const int NIIF_USER = 0x04;
    private const int NIIF_NOSOUND = 0x10;
    private const int NIIF_LARGE_ICON = 0x20;

    /// <summary>Pixels on a side for the avatar: enough for a 300 % screen, where the toast draws it at about 96.</summary>
    private const int AvatarIconSize = 96;

    /// <summary>The icon-format version CreateIconFromResourceEx expects; any other value is refused.</summary>
    private const int IconFormatVersion = 0x00030000;
    private const int NIN_BALLOONUSERCLICK = 0x0400 + 5;   // WM_USER + 5

    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private IntPtr _icon;

    /// <summary>False when <see cref="_icon"/> is the shared system icon, which must never be destroyed.</summary>
    private bool _ownsIcon;

    /// <summary>
    /// Sent to every top-level window when Explorer restarts. The notification
    /// area is rebuilt from scratch at that point and forgets every icon, so
    /// ours has to be added again or notifications silently stop.
    /// </summary>
    private readonly uint _taskbarCreatedMessage;

    /// <summary>Held in a field: the native side keeps calling this delegate, and a delegate only reachable from native code would be garbage-collected out from under it.</summary>
    private readonly Win32Properties.CustomWndProcHookCallback _hook;

    /// <summary>The picture on the notification currently showing, kept alive until the next one replaces it.</summary>
    private IntPtr _balloonIcon;

    /// <summary>The notification the balloon shows, until it is clicked: a balloon can only be clicked once.</summary>
    private Models.DesktopNotification? _showing;

    private bool _disposed;

    public event EventHandler<Models.DesktopNotification>? Clicked;

    public WindowsTrayNotifier(Window window, string? iconPath)
    {
        _window = window;
        _hwnd = window.TryGetPlatformHandle()?.Handle
            ?? throw new InvalidOperationException("The window has no native handle yet.");

        // The logo in the chosen tint when its file is there (see AppIcon),
        // else the one built into the executable.
        _icon = ExtractIcon(iconPath);
        if (_icon == IntPtr.Zero)
        {
            _icon = ExtractIcon(Environment.ProcessPath);
        }
        _ownsIcon = _icon != IntPtr.Zero;

        // Windows accepts a notification-area icon with no image, then
        // silently drops every notification sent through it — nothing
        // fails, nothing shows. Almatter.exe carries its own icon, but an
        // executable built without one (seen with a test harness) would lose
        // all mention notifications without a trace, so fall back to the
        // stock application icon.
        if (_icon == IntPtr.Zero)
        {
            _icon = LoadIconW(IntPtr.Zero, IdiApplication);
        }

        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
        _hook = OnWindowMessage;
        Win32Properties.AddWndProcHookCallback(window, _hook);

        if (!AddIcon())
        {
            Dispose();
            throw new InvalidOperationException("Shell_NotifyIcon refused to add the icon.");
        }
    }

    /// <summary>
    /// The first icon in an .ico or executable file, or zero. ExtractIconW
    /// answers 1, not zero, for a file that holds no icon at all.
    /// </summary>
    private static IntPtr ExtractIcon(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return IntPtr.Zero;
        }
        var icon = ExtractIconW(IntPtr.Zero, path, 0);
        return icon == new IntPtr(1) ? IntPtr.Zero : icon;
    }

    public void SetIcon(string? iconPath)
    {
        if (_disposed)
        {
            return;
        }
        var icon = ExtractIcon(iconPath);
        if (icon == IntPtr.Zero)
        {
            return;
        }
        var data = NewData();
        data.uFlags = NIF_ICON;
        data.hIcon = icon;
        if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
        {
            DestroyIcon(icon);
            return;
        }
        // The shell has its own copy now; the old one can go.
        var previous = _icon;
        var ownedPrevious = _ownsIcon;
        _icon = icon;
        _ownsIcon = true;
        if (ownedPrevious)
        {
            DestroyIcon(previous);
        }
    }

    public void Show(Models.DesktopNotification notification)
    {
        if (_disposed)
        {
            return;
        }

        // The previous notification's picture can only go once the shell has
        // moved on to this one.
        var previousAvatar = _balloonIcon;
        _balloonIcon = CreatePictureIcon(notification);
        _showing = notification;

        var data = NewData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = Truncate(notification.IsPersonal ? "🔔 " + notification.Title : notification.Title, 63);
        data.szInfo = Truncate(notification.Text, 255);
        data.dwInfoFlags = _balloonIcon != IntPtr.Zero ? NIIF_USER | NIIF_LARGE_ICON : NIIF_INFO;
        // One of Almatter's own sounds: the balloon goes out silent and the
        // app plays the sound itself, once the balloon is on its way.
        var ownSound = notification.PlaysSound && notification.Sound != Models.AppNotificationSound.Default;
        if (!notification.PlaysSound || ownSound)
        {
            data.dwInfoFlags |= NIIF_NOSOUND;
        }
        data.hBalloonIcon = _balloonIcon;
        data.uTimeoutOrVersion = 6000;
        if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
        {
            Diagnostics.CrashLogger.Write("notifications", $"Shell_NotifyIconW refused the notification (error {Marshal.GetLastPInvokeError()})");
        }
        else if (ownSound && OperatingSystem.IsWindows())
        {
            NotificationSounds.PlayForWindowsNotification(notification.Sound);
        }

        if (previousAvatar != IntPtr.Zero)
        {
            DestroyIcon(previousAvatar);
        }
    }

    /// <summary>
    /// The notification's picture as a Windows icon: the avatar cut into a
    /// circle like everywhere else in the app, or the person's initials, plus
    /// the green pastille on a personal one. Windows builds an icon straight
    /// from PNG bytes, so the picture Skia draws needs no pixel copying of
    /// our own. Zero when it can't be drawn — the notification then goes out
    /// without one rather than not at all.
    /// </summary>
    private static IntPtr CreatePictureIcon(Models.DesktopNotification notification)
    {
        try
        {
            var png = RoundAvatar.NotificationPicture(notification.AvatarPath, notification.Initials, notification.AvatarHex, notification.Badge, AvatarIconSize);
            if (png is null)
            {
                return IntPtr.Zero;
            }
            return CreateIconFromResourceEx(png, png.Length, true, IconFormatVersion, AvatarIconSize, AvatarIconSize, 0);
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLogger.Write("notifications: avatar icon", ex);
            return IntPtr.Zero;
        }
    }

    private bool AddIcon()
    {
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _icon;
        data.szTip = "Almatter";
        return Shell_NotifyIconW(NIM_ADD, ref data);
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            // The low word carries the event whichever notify-icon version is in force.
            if ((lParam.ToInt64() & 0xFFFF) == NIN_BALLOONUSERCLICK && _showing is { } clicked)
            {
                _showing = null;
                Clicked?.Invoke(this, clicked);
            }
            handled = true;
        }
        else if (msg == _taskbarCreatedMessage && _taskbarCreatedMessage != 0)
        {
            AddIcon();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        var data = NewData();
        Shell_NotifyIconW(NIM_DELETE, ref data);
        Win32Properties.RemoveWndProcHookCallback(_window, _hook);
        if (_ownsIcon)
        {
            DestroyIcon(_icon);
        }
        if (_balloonIcon != IntPtr.Zero)
        {
            DestroyIcon(_balloonIcon);
            _balloonIcon = IntPtr.Zero;
        }
    }

    private NOTIFYICONDATAW NewData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = IconId,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    /// <summary>The struct's text fields have fixed capacities, terminator included.</summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : Models.TextTruncation.Head(value, max - 1) + "…";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr instance, string exeFileName, int iconIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(byte[] iconBits, int size, [MarshalAs(UnmanagedType.Bool)] bool isIcon, int version, int width, int height, int flags);

    private static readonly IntPtr IdiApplication = new(32512);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr iconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string message);
}
