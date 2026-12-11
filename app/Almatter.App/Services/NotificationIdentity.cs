using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Platform;
using Almatter.App.Diagnostics;
using Almatter.App.Models;
using Microsoft.Win32;

namespace Almatter.App.Services;

/// <summary>
/// The name and logo Windows shows at the top of Almatter's notifications —
/// on screen, in the notification centre and on the lock screen.
///
/// Without an identity of its own, Windows draws that header from the icon
/// built into Almatter.exe, which is the blue logo forever: the tint picked in
/// Apparence never reached it. So the process takes an explicit
/// AppUserModelID at startup, and the app registers that ID under
/// HKCU\Software\Classes\AppUserModelId with a display name and a PNG of the
/// logo in the chosen tint. Windows reads that PNG for every notification, so
/// a change of tint shows on the very next one (checked 2026-11-30 with a
/// scratch probe: orange, then green at the same path, no caching).
///
/// The ID is process-wide, so it also decides how the taskbar groups the
/// windows: the installer gives the Start menu and desktop shortcuts the same
/// ID (installer/Almatter.iss, AppUserModelID), else a pinned shortcut and the
/// running window would show as two buttons. A pin made before this version
/// has no ID and needs pinning again once.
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

    /// <summary>The logo PNG in the current tint once <see cref="Sync"/> has written it; null before, or if it couldn't be.</summary>
    public static string? IconPath { get; private set; }

    private const string RegistryKeyPath =@"Software\Classes\AppUserModelId\" + AppUserModelId;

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
    /// Brings the registered logo to <paramref name="tint"/>: writes the PNG
    /// into the app's folder when it differs, then the registry values when
    /// they differ. Best effort — on failure notifications keep the
    /// executable's logo, as before.
    /// </summary>
    public static void Sync(AppIconTint tint)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }
        try
        {
            byte[] ico;
            using (var stream = AssetLoader.Open(AppIconTints.ResourceUri(AppIconTints.Known(tint))))
            using (var copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                ico = copy.ToArray();
            }
            var png = IconPng.Largest(ico);
            if (png is null)
            {
                CrashLogger.Write("notification identity", "the tint's .ico holds no PNG image");
                return;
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

/// <summary>Reads the PNG images an .ico file can carry (Windows Vista onwards stores the large sizes that way).</summary>
internal static class IconPng
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// The largest PNG-encoded image in <paramref name="ico"/>, or null when it
    /// holds none or isn't a well-formed icon. Every offset is checked against
    /// the file's length before use.
    /// </summary>
    public static byte[]? Largest(ReadOnlySpan<byte> ico)
    {
        // ICONDIR: reserved 0, type 1 (icon), count; then 16-byte entries.
        if (ico.Length < 6 || BitConverter.ToUInt16(ico[0..2]) != 0 || BitConverter.ToUInt16(ico[2..4]) != 1)
        {
            return null;
        }
        int count = BitConverter.ToUInt16(ico[4..6]);
        byte[]? best = null;
        var bestSide = 0;
        for (var i = 0; i < count; i++)
        {
            var entry = 6 + 16 * i;
            if (entry + 16 > ico.Length)
            {
                return best;
            }
            // Width byte 0 means 256.
            var side = ico[entry] == 0 ? 256 : ico[entry];
            var size = BitConverter.ToUInt32(ico[(entry + 8)..(entry + 12)]);
            var offset = BitConverter.ToUInt32(ico[(entry + 12)..(entry + 16)]);
            if (size < (uint)PngSignature.Length || offset > (uint)ico.Length || size > (uint)ico.Length - offset)
            {
                continue;
            }
            var image = ico.Slice((int)offset, (int)size);
            if (image.StartsWith(PngSignature) && side > bestSide)
            {
                best = image.ToArray();
                bestSide = side;
            }
        }
        return best;
    }
}
