using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;
using Almatter.App.Localization;
using Avalonia.Threading;
using SkiaSharp;
using Tmds.DBus.Protocol;

namespace Almatter.App.Services;

/// <summary>
/// Desktop notifications through the freedesktop notification service
/// (org.freedesktop.Notifications on the session bus) — what GNOME, KDE,
/// XFCE, Cinnamon, mako, dunst… all answer to. The Linux counterpart of
/// <see cref="WindowsTrayNotifier"/>.
///
/// The picture is the same one Windows shows (photo or initials, plus the
/// green pastille), sent as raw pixels in the "image-data" hint, so no file
/// is written for it. Clicking a notification raises the service's
/// "ActionInvoked" signal for its "default" action.
///
/// Unlike a Windows balloon, a notification here stays in the desktop's list
/// after it leaves the screen, and any of them can be clicked later: each one
/// is remembered by its id so the click opens that message, not the latest.
///
/// One connection for the app's lifetime, opened on the first notification;
/// every call runs on the thread pool, one after the other, so a slow or
/// missing service never holds up the UI. When the service is gone (none
/// installed, or restarted), the notification is dropped and the next one
/// connects again. Uses Tmds.DBus.Protocol, as <see cref="LinuxSecretStore"/>.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxDesktopNotifier : IDesktopNotifier
{
    private const string Bus = "org.freedesktop.Notifications";
    private const string ObjectPath = "/org/freedesktop/Notifications";
    private const string Interface = "org.freedesktop.Notifications";

    /// <summary>The action a click on the notification itself invokes, in every implementation of the spec.</summary>
    private const string DefaultAction = "default";

    /// <summary>Pixels on a side: GNOME draws the picture at 48 logical pixels, so this covers a 200 % screen.</summary>
    private const int PictureSize = 96;

    /// <summary>
    /// Longer than any desktop shows on screen. The body is the start of the
    /// message (already cut by the view model), the title a name and a channel.
    /// </summary>
    private const int MaxTitleLength = 120;
    private const int MaxBodyLength = 400;

    /// <summary>
    /// Notifications that can still be clicked are remembered; past this many
    /// the oldest are forgotten (a click on one then does nothing), so a long
    /// session with a service that never reports closures can't grow without end.
    /// </summary>
    private const int MaxRemembered = 200;

    private readonly object _lock = new();
    private readonly Dictionary<uint, Models.DesktopNotification> _shown = [];
    private readonly Queue<uint> _shownOrder = new();
    private Task _queue = Task.CompletedTask;
    private bool _disposed;

    // Touched only from the queue, one call at a time.
    private DBusConnection? _connection;
    private IDisposable? _actionWatch;
    private IDisposable? _closedWatch;
    private bool _bodyMarkup;
    private bool _failureLogged;

    public event EventHandler<Models.DesktopNotification>? Clicked;

    public void Show(Models.DesktopNotification notification)
    {
        // The picture is drawn here, on the caller's thread, like on Windows;
        // only the bus traffic is queued.
        var picture = Picture(notification);
        Enqueue(() => ShowAsync(notification, picture));
    }

    /// <summary>The tint's logo comes from <see cref="NotificationIdentity.IconPath"/> at each notification; nothing to redraw here.</summary>
    public void SetIcon(string? iconPath) { }

    private void Enqueue(Func<Task> work)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _queue = _queue.ContinueWith(_ => work(), TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ShowAsync(Models.DesktopNotification notification, NotificationPayload.Pixels? picture)
    {
        try
        {
            var connection = await ConnectAsync();
            var title = notification.IsPersonal ? "🔔 " + notification.Title : notification.Title;
            var body = Truncate(notification.Text, MaxBodyLength);
            if (_bodyMarkup)
            {
                // The service reads the body as markup: a message containing
                // "<b>" or "<a href=…>" must show as typed, not be obeyed.
                body = NotificationPayload.EscapeMarkup(body);
            }
            // One of Almatter's own sounds goes as a file the desktop plays;
            // the system's own, or a file that couldn't be written, by name.
            var soundFile = notification.PlaysSound ? NotificationSounds.LinuxFilePath(notification.Sound) : null;
            var id = await connection.CallMethodAsync(
                NotifyMessage(connection, Truncate(title, MaxTitleLength), body, picture, notification.PlaysSound, soundFile, NotificationIdentity.IconPath),
                static (Message message, object? _) => message.GetBodyReader().ReadUInt32(), null);
            Remember(id, notification);
        }
        catch (Exception ex)
        {
            Disconnect();
            if (!_failureLogged)
            {
                // Once: without a notification service every message would log it.
                _failureLogged = true;
                Diagnostics.CrashLogger.Write("notifications: not shown", ex);
            }
        }
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        if (_connection is not null)
        {
            return _connection;
        }
        var address = DBusAddress.Session ?? throw new InvalidOperationException("No session bus.");
        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync();

            // No sender in the rules: the service signals from its unique bus
            // name (":1.42"), not the well-known one. Path and interface are
            // specific enough, and the ids are checked against our own.
            _actionWatch = await connection.WatchSignalAsync(
                null, ObjectPath, Interface, "ActionInvoked",
                static (Message message, object? _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Id: reader.ReadUInt32(), Action: reader.ReadString());
                },
                (Notification<(uint Id, string Action)> signal) =>
                {
                    // Value first: Notification.Exception throws on anything
                    // but a completion, and a handler that throws stops the
                    // connection from dispatching anything after it.
                    if (signal.HasValue && signal.Value.Action == DefaultAction)
                    {
                        OnClicked(signal.Value.Id);
                    }
                },
                ObserverFlags.None, emitOnCapturedContext: false);

            _closedWatch = await connection.WatchSignalAsync(
                null, ObjectPath, Interface, "NotificationClosed",
                static (Message message, object? _) => message.GetBodyReader().ReadUInt32(),
                (Notification<uint> signal) =>
                {
                    if (signal.HasValue)
                    {
                        Forget(signal.Value);
                    }
                },
                ObserverFlags.None, emitOnCapturedContext: false);

            var capabilities = await connection.CallMethodAsync(
                GetCapabilitiesMessage(connection),
                static (Message message, object? _) => message.GetBodyReader().ReadArrayOfString(), null);
            _bodyMarkup = Array.IndexOf(capabilities, "body-markup") >= 0;

            _connection = connection;
            return connection;
        }
        catch
        {
            _actionWatch?.Dispose();
            _closedWatch?.Dispose();
            _actionWatch = _closedWatch = null;
            connection.Dispose();
            throw;
        }
    }

    private void Disconnect()
    {
        _actionWatch?.Dispose();
        _closedWatch?.Dispose();
        _connection?.Dispose();
        _actionWatch = _closedWatch = null;
        _connection = null;
    }

    private void Remember(uint id, Models.DesktopNotification notification)
    {
        lock (_lock)
        {
            if (_shown.TryAdd(id, notification))
            {
                _shownOrder.Enqueue(id);
            }
            else
            {
                _shown[id] = notification;
            }
            while (_shownOrder.Count > MaxRemembered)
            {
                _shown.Remove(_shownOrder.Dequeue());
            }
        }
    }

    /// <summary>Its id stays in the order queue until it reaches the front; only the lookup goes now.</summary>
    private void Forget(uint id)
    {
        lock (_lock)
        {
            _shown.Remove(id);
        }
    }

    private void OnClicked(uint id)
    {
        Models.DesktopNotification? notification;
        lock (_lock)
        {
            if (_disposed || !_shown.Remove(id, out notification))
            {
                // Another app's notification (the signal may reach every
                // listener), or one already forgotten.
                return;
            }
        }
        Dispatcher.UIThread.Post(() => Clicked?.Invoke(this, notification));
    }

    public void Dispose()
    {
        Task pending;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            pending = _queue;
            _shown.Clear();
            _shownOrder.Clear();
        }
        // After the queue: a notification being sent finishes with the
        // connection it started on, then the connection goes.
        _ = pending.ContinueWith(_ => Disconnect(), TaskScheduler.Default);
    }

    // Each message is built by its own method and sent afterwards: disposing
    // the writer while a send was still in flight let the bus receive
    // damaged bytes (see LinuxSecretStore).

    private static MessageBuffer GetCapabilitiesMessage(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, ObjectPath, Interface, "GetCapabilities", null, MessageFlags.None);
        return writer.CreateMessage();
    }

    private static MessageBuffer NotifyMessage(DBusConnection connection, string title, string body, NotificationPayload.Pixels? picture, bool playsSound, string? soundFile, string? appIcon)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, ObjectPath, Interface, "Notify", "susssasa{sv}i", MessageFlags.None);
        writer.WriteString(NotificationIdentity.DisplayName);
        writer.WriteUInt32(0);                     // a new notification, not a replacement
        writer.WriteString(appIcon is null ? "" : new Uri(appIcon).AbsoluteUri);
        writer.WriteString(title);
        writer.WriteString(body);
        // The label is what services that draw action buttons would show;
        // "default" itself is the click on the notification, never a button.
        writer.WriteArray(new[] { DefaultAction, Loc.S.NotificationOpenAction });

        var hints = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("category");
        writer.WriteVariantString("im.received");
        writer.WriteDictionaryEntryStart();
        writer.WriteString(!playsSound ? "suppress-sound" : soundFile is null ? "sound-name" : "sound-file");
        if (playsSound)
        {
            writer.WriteVariantString(soundFile ?? NotificationSounds.FreedesktopSoundName);
        }
        else
        {
            writer.WriteVariantBool(true);
        }
        if (picture is { } pixels)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString("image-data");
            writer.WriteSignature("(iiibiiay)");
            writer.WriteStructureStart();
            writer.WriteInt32(pixels.Width);
            writer.WriteInt32(pixels.Height);
            writer.WriteInt32(pixels.Width * 4);  // row stride
            writer.WriteBool(true);               // has alpha
            writer.WriteInt32(8);                 // bits per sample
            writer.WriteInt32(4);                 // channels
            writer.WriteArray(pixels.Rgba);
        }
        writer.WriteDictionaryEnd(hints);

        writer.WriteInt32(-1);                     // how long it stays on screen: the desktop's choice
        return writer.CreateMessage();
    }

    private static NotificationPayload.Pixels? Picture(Models.DesktopNotification notification)
    {
        try
        {
            var png = RoundAvatar.NotificationPicture(notification.AvatarPath, notification.Initials, notification.AvatarHex, notification.Badge, PictureSize);
            return png is null ? null : NotificationPayload.ToRgba(png);
        }
        catch (Exception ex)
        {
            // The notification then goes out without a picture rather than not at all.
            Diagnostics.CrashLogger.Write("notifications: picture", ex);
            return null;
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : Models.TextTruncation.Head(value, max - 1) + "…";
}

/// <summary>
/// What a freedesktop notification carries, prepared without any D-Bus: kept
/// apart from <see cref="LinuxDesktopNotifier"/> so the tests can run it on
/// any system.
/// </summary>
internal static class NotificationPayload
{
    internal readonly record struct Pixels(int Width, int Height, byte[] Rgba);

    /// <summary>
    /// PNG bytes as the spec's "image-data" wants them: rows of R, G, B, A
    /// bytes, alpha not premultiplied. Null when the bytes don't decode.
    /// </summary>
    internal static Pixels? ToRgba(byte[] png)
    {
        using var decoded = SKImage.FromEncodedData(png);
        if (decoded is null)
        {
            return null;
        }
        var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var converted = new SKBitmap(info);
        using var target = converted.PeekPixels();
        if (target is null || !decoded.ReadPixels(target))
        {
            return null;
        }
        // RowBytes equals Width * 4 for a bitmap we allocated ourselves.
        return new Pixels(info.Width, info.Height, converted.Bytes);
    }

    /// <summary>The three characters that mean something in the notification markup (a subset of XML).</summary>
    internal static string EscapeMarkup(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            escaped.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                _ => c.ToString(),
            });
        }
        return escaped.ToString();
    }
}
