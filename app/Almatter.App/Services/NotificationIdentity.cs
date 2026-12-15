using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Platform;
using Almatter.App.Diagnostics;
using Microsoft.Win32;

namespace Almatter.App.Services;

/// <summary>
/// The name and logo Windows shows at the top of Almatter's notifications —
/// on screen, in the notification centre and on the lock screen.
///
/// The process takes an explicit AppUserModelID at startup, and the app
/// registers that ID under HKCU\Software\Classes\AppUserModelId with a
/// display name and a PNG of the logo, which Windows reads for every
/// notification. The ID also names Almatter's notification settings in
/// Windows (NotificationSounds reads them).
///
/// The ID is process-wide, so it also decides how the taskbar groups the
/// windows: the installer gives the Start menu and desktop shortcuts the same
/// ID (installer/Almatter.iss, AppUserModelID), else a pinned shortcut and the
/// running window would show as two buttons.
///
/// On Linux there is no registration: the name and the logo travel with each
/// notification (LinuxDesktopNotifier), so <see cref="Sync"/> only writes the
/// PNG and <see cref="IconPath"/> points at it. Nothing happens on other
/// systems (docs/PLATFORM_PORTABILITY.md).
/// </summary>
internal static class NotificationIdentity
{
#if DEBUG
    // A Debug build has a logo of its own (yellow corner) and must not
    // overwrite the installed copy's registration.
    public const string AppUserModelId = "Almatter.Desktop.Debug";
    public const string DisplayName = "Almatter (Debug)";
    private const string IconFileName = "notification-icon-debug.png";
#else
    /// <summary>Must match AppUserModelID in installer/Almatter.iss.</summary>
    public const string AppUserModelId = "Almatter.Desktop";
    public const string DisplayName = "Almatter";
    private const string IconFileName = "notification-icon.png";
#endif

    /// <summary>The logo, 256 px. A Debug build swaps in its marked version at the same path (see the csproj).</summary>
    private static readonly Uri LogoUri = new("avares://Almatter/Assets/almatter-logo.png");

    /// <summary>The logo PNG once <see cref="Sync"/> has written it; null before, or if it couldn't be.</summary>
    public static string? IconPath { get; private set; }

    private const string RegistryKeyPath = @"Software\Classes\AppUserModelId\" + AppUserModelId;

    /// <summary>
    /// Takes the ID for this process. Called in Program.Main before any window
    /// exists: a window created earlier would keep the old grouping.
    /// </summary>
    public static void Claim()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            var result = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            if (result < 0)
            {
                CrashLogger.Write("notification identity", $"SetCurrentProcessExplicitAppUserModelID failed (0x{result:X8})");
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("notification identity", ex);
        }
    }

    /// <summary>
    /// Writes the logo PNG into the app's folder when it differs (an older
    /// version may have left one in another colour), then the registry values
    /// when they differ. Best effort — on failure notifications keep the
    /// executable's logo.
    /// </summary>
    public static void Sync()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }
        try
        {
            byte[] png;
            using (var stream = AssetLoader.Open(LogoUri))
            using (var copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                png = copy.ToArray();
            }

            Directory.CreateDirectory(PrivateFolder.AppFolder);
            var path = Path.Combine(PrivateFolder.AppFolder, IconFileName);
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(png))
            {
                // Written beside it, then swapped in whole: Windows may read
                // it for a notification at any moment.
                var temporary = path + ".new";
                File.WriteAllBytes(temporary, png);
                File.Move(temporary, path, overwrite: true);
            }
            IconPath = path;

            if (!OperatingSystem.IsWindows())
            {
                return;
            }
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            SetIfDifferent(key, "DisplayName", DisplayName);
            SetIfDifferent(key, "IconUri", path);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("notification identity: logo not registered", ex);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetIfDifferent(RegistryKey key, string name, string value)
    {
        if (key.GetValue(name) as string != value)
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
