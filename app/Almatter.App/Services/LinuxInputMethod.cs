using System;

namespace Almatter.App.Services;

/// <summary>
/// Whether Avalonia's Linux (X11) windows talk to an input method — IBus or
/// Fcitx over D-Bus — or type on their own.
///
/// Bridged, dead keys type nothing: "^" then "e" gives no "ê" (user report,
/// GNOME 48 on Wayland, reproduced on Debian 13). Avalonia keeps the old X11
/// composition running beside the bridge. X11 swallows the "^" press, so
/// IBus never sees it, then hands the composed "ê" on as a made-up key with
/// no key code; Avalonia passes that to IBus, which drops it, and the
/// letter goes with it (seen in a D-Bus trace: ProcessKeyEvent 0, -8).
/// Without the bridge, the X11 composition works alone and every accent
/// types, as checked in the same session.
///
/// The bridge stays where it is needed: Chinese, Japanese, Korean and
/// Vietnamese are typed through an input method, so their locales keep it
/// (Avalonia's own rule for its automatic mode). Anyone else who needs it
/// sets AVALONIA_IM_MODULE to ibus, fcitx or fcitx5; "none" turns it off
/// whatever the locale. Avalonia's automatic mode is not used as is: it
/// would ignore an explicit AVALONIA_IM_MODULE=ibus.
/// </summary>
internal static class LinuxInputMethod
{
    public static bool UseBridge() => UseBridge(Environment.GetEnvironmentVariable);

    internal static bool UseBridge(Func<string, string?> environment)
    {
        var requested = environment("AVALONIA_IM_MODULE");
        if (!string.IsNullOrEmpty(requested))
        {
            return requested != "none";
        }

        // The locale that decides the characters typed: LC_ALL overrides
        // LC_CTYPE, which overrides LANG.
        var locale = FirstSet(environment("LC_ALL"), environment("LC_CTYPE"), environment("LANG"));
        return locale is not null
            && (locale.StartsWith("zh", StringComparison.Ordinal)
                || locale.StartsWith("ja", StringComparison.Ordinal)
                || locale.StartsWith("ko", StringComparison.Ordinal)
                || locale.StartsWith("vi", StringComparison.Ordinal));
    }

    private static string? FirstSet(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }
        return null;
    }
}
