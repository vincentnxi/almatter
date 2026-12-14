using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Almatter.App.Diagnostics;
using Almatter.App.Models;
using Avalonia.Platform;
using Microsoft.Win32;

namespace Almatter.App.Services;

/// <summary>
/// Almatter's own notification sounds (Assets/Sounds), and the test button
/// of the Son page.
///
/// "Par défaut" is left to the system, exactly as before: the notification
/// plays it itself. One of Almatter's own goes a different way on each
/// system. On Windows the notification goes out silent (the balloon API
/// takes no sound of ours) and the app plays the sound next to it, from
/// memory. On Linux the notification carries the path of the sound in its
/// <c>sound-file</c> hint and the desktop plays it, so it follows the
/// desktop's own do-not-disturb and volume; that needs a real file, written
/// once into the app's private folder.
///
/// The sounds are part of the executable and never come from settings or
/// the server: a setting only picks one of them by number, so no path or
/// name the user or a server controls ever reaches a system call.
/// </summary>
internal static class NotificationSounds
{
    /// <summary>The file in Assets/Sounds; null for the system's own.</summary>
    internal static string? FileName(AppNotificationSound sound) => sound switch
    {
        AppNotificationSound.Drop => "drop.wav",
        AppNotificationSound.Chime => "chime.wav",
        AppNotificationSound.Glass => "glass.wav",
        AppNotificationSound.Wood => "wood.wav",
        AppNotificationSound.Breath => "breath.wav",
        AppNotificationSound.Bubble => "bubble.wav",
        _ => null,
    };

    /// <summary>The Linux freedesktop sound theme's name for a new instant message, used by "Par défaut".</summary>
    internal const string FreedesktopSoundName = "message-new-instant";

    private static readonly object Gate = new();

    /// <summary>Loaded on first use and kept: a few tens of kilobytes each.</summary>
    private static readonly Dictionary<AppNotificationSound, byte[]> Loaded = [];

    private static byte[]? Bytes(AppNotificationSound sound)
    {
        if (FileName(sound) is not { } file)
        {
            return null;
        }
        lock (Gate)
        {
            if (Loaded.TryGetValue(sound, out var cached))
            {
                return cached;
            }
            try
            {
                using var stream = AssetLoader.Open(new Uri($"avares://Almatter/Assets/Sounds/{file}"));
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                var bytes = copy.ToArray();
                Loaded[sound] = bytes;
                return bytes;
            }
            catch (Exception ex)
            {
                CrashLogger.Write("sounds: could not load " + file, ex);
                return null;
            }
        }
    }

    /// <summary>
    /// The Son page's play button: the sound as a notification would make
    /// it. Played even when notifications are held back, since the user
    /// just asked to hear it. Never throws; a sound that can't be played
    /// stays silent and goes to the log.
    /// </summary>
    public static void Preview(AppNotificationSound sound)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsSound.Play(sound);
            }
            else if (OperatingSystem.IsLinux())
            {
                // Writing the file and looking for a player both touch the
                // disk: not on the UI thread.
                _ = Task.Run(() => LinuxPreview(sound));
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("sounds: preview failed", ex);
        }
    }

    /// <summary>
    /// Windows, for a notification going out with one of Almatter's own
    /// sounds (it went out silent): plays the sound unless Windows is
    /// holding notifications back, as it would have muted its own.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void PlayForWindowsNotification(AppNotificationSound sound)
    {
        try
        {
            if (WindowsSound.NotificationsMayRing())
            {
                WindowsSound.Play(sound);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("sounds: notification sound failed", ex);
        }
    }

    // ── Linux ────────────────────────────────────────────────────────

    /// <summary>
    /// The sound as a file the desktop can open, written once into the app's
    /// private folder (see PrivateFolder) and rewritten whenever it differs
    /// from the copy in the executable, so a new version's sound replaces an
    /// old one. Null for "Par défaut", or when it couldn't be written.
    /// </summary>
    internal static string? LinuxFilePath(AppNotificationSound sound)
    {
        if (FileName(sound) is not { } file || Bytes(sound) is not { } bytes)
        {
            return null;
        }
        var folder = Path.Combine(PrivateFolder.AppFolder, "sounds");
        var path = Path.Combine(folder, file);
        try
        {
            lock (Gate)
            {
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    Directory.CreateDirectory(folder);
                    AtomicFile.WriteAllBytes(path, bytes);
                }
            }
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLogger.Write("sounds: could not write " + file, ex);
            return null;
        }
    }

    /// <summary>
    /// There is no sound call on Linux short of a sound library, so the
    /// preview asks the desktop's usual players, in the order they are found
    /// on current systems: PipeWire's, PulseAudio's, then ALSA's. The
    /// arguments go as a list, never through a shell.
    /// </summary>
    private static void LinuxPreview(AppNotificationSound sound)
    {
        string[][] attempts;
        if (sound == AppNotificationSound.Default)
        {
            attempts = [["canberra-gtk-play", "-i", FreedesktopSoundName]];
        }
        else if (LinuxFilePath(sound) is { } path)
        {
            attempts = [["pw-play", path], ["paplay", path], ["aplay", "-q", path]];
        }
        else
        {
            return;
        }

        foreach (var attempt in attempts)
        {
            var start = new ProcessStartInfo(attempt[0]) { UseShellExecute = false };
            foreach (var argument in attempt.Skip(1))
            {
                start.ArgumentList.Add(argument);
            }
            try
            {
                using (Process.Start(start))
                {
                }
                return;
            }
            catch (Win32Exception)
            {
                // Not installed here: try the next one.
            }
        }
        CrashLogger.Write("sounds", "no sound player found for the preview");
    }

    // ── Windows ──────────────────────────────────────────────────────

    /// <summary>
    /// PlaySound from winmm, the plain Win32 call: asynchronous, and in the
    /// system's notification-sounds volume (SND_SYSTEM), so the volume mixer's
    /// "System sounds" slider governs it like the system's own. Plain
    /// DllImport, no unsafe code.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static class WindowsSound
    {
        private const uint SND_ASYNC = 0x0001;
        private const uint SND_NODEFAULT = 0x0002;
        private const uint SND_MEMORY = 0x0004;
        private const uint SND_ALIAS = 0x00010000;
        private const uint SND_SYSTEM = 0x00200000;

        /// <summary>The sound Windows plays for a notification, as named under Sons in the Control Panel.</summary>
        private const string SystemNotificationAlias = "Notification.Default";

        /// <summary>
        /// Each sound in native memory, allocated once and never freed:
        /// PlaySound reads an asynchronous sound from memory while it plays,
        /// so that memory must outlive any sound still playing, and the next
        /// call can cut one short at any moment. Kept for the life of the
        /// process, it can never be read after being freed.
        /// </summary>
        private static readonly Dictionary<AppNotificationSound, IntPtr> Native = [];

        public static void Play(AppNotificationSound sound)
        {
            if (sound == AppNotificationSound.Default)
            {
                PlaySoundAlias(SystemNotificationAlias, IntPtr.Zero, SND_ALIAS | SND_ASYNC | SND_NODEFAULT | SND_SYSTEM);
                return;
            }
            if (NativeCopy(sound) is { } memory && memory != IntPtr.Zero)
            {
                PlaySoundMemory(memory, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT | SND_SYSTEM);
            }
        }

        private static IntPtr? NativeCopy(AppNotificationSound sound)
        {
            lock (Gate)
            {
                if (Native.TryGetValue(sound, out var existing))
                {
                    return existing;
                }
            }
            if (Bytes(sound) is not { } bytes)
            {
                return null;
            }
            lock (Gate)
            {
                if (Native.TryGetValue(sound, out var existing))
                {
                    return existing;
                }
                var memory = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, memory, bytes.Length);
                Native[sound] = memory;
                return memory;
            }
        }

        private const int QUNS_ACCEPTS_NOTIFICATIONS = 5;
        private const int QUNS_APP = 7;

        /// <summary>
        /// Whether Windows would let a notification of ours make a sound. The
        /// balloon's own sound is held back by the system; ours, played
        /// beside it, has to ask the same questions itself: full-screen
        /// presentation or game, quiet hours, notifications or their sounds
        /// turned off for every app or for Almatter. Any doubt (a value that
        /// can't be read) leaves the sound on, as the system's would be.
        /// </summary>
        public static bool NotificationsMayRing()
        {
            if (SHQueryUserNotificationState(out var state) == 0
                && state != QUNS_ACCEPTS_NOTIFICATIONS && state != QUNS_APP)
            {
                return false;
            }

            const string Root = @"Software\Microsoft\Windows\CurrentVersion\";
            return ReadDword(Root + "PushNotifications", "ToastEnabled") != 0
                && ReadDword(Root + @"Notifications\Settings", "NOC_GLOBAL_SETTING_ALLOW_NOTIFICATION_SOUND") != 0
                && ReadDword(Root + @"Notifications\Settings\" + NotificationIdentity.AppUserModelId, "Enabled") != 0;
        }

        /// <summary>The value, or -1 when it isn't there (the system's default then applies, which is on).</summary>
        private static int ReadDword(string keyPath, string name)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(keyPath);
                return key?.GetValue(name) is int value ? value : -1;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return -1;
            }
        }

        [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PlaySoundAlias(string sound, IntPtr module, uint flags);

        [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PlaySoundMemory(IntPtr sound, IntPtr module, uint flags);

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);
    }
}
