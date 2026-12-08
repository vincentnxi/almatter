using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Almatter.App.Services;

/// <summary>
/// Works around a leak in Avalonia's Windows text input (Imm32InputMethod,
/// same code in 12.1.6 and 12.2.0): every time keyboard focus came back to
/// a text box, the process lost one USER object for good. Windows stops a
/// process at 10,000, and each channel switch focuses the composer, so a
/// window left open for weeks crept towards that limit (about 200 a day in
/// the 2026-12 memory log).
///
/// What Avalonia does: when focus leaves a text box it detaches the
/// window's input context (ImmAssociateContext(hwnd, 0)). When focus
/// returns it finds none attached, creates a new one (ImmCreateContext)
/// and attaches it; the next time focus leaves, that one is detached in
/// turn and never destroyed (no ImmDestroyContext anywhere).
///
/// The fix: just before a text box takes focus, if the window has no
/// context attached, give it back its own default one
/// (ImmAssociateContextEx with IACE_DEFAULT). Avalonia then finds a context
/// and uses it instead of creating one. The default context belongs to the
/// window and goes away with it, so detaching it again later loses nothing.
/// Avalonia's own behaviour is unchanged: text input on in text boxes, off
/// elsewhere. A window that already has a context attached is left alone.
///
/// Windows only, plain DllImport, no unsafe code. Remove once Avalonia
/// destroys the contexts it creates.
/// </summary>
internal static class ImeContextLeakGuard
{
    private const uint IACE_DEFAULT = 0x0010;

    public static void Install()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // A class handler runs as focus arrives, before Avalonia's input
        // method enables text input: that step is posted to the dispatcher
        // by the same focus change, so it runs after this.
        InputElement.GotFocusEvent.AddClassHandler<TextBox>(
            (textBox, _) => RestoreDefaultContext(textBox),
            RoutingStrategies.Direct | RoutingStrategies.Bubble,
            handledEventsToo: true);
    }

    private static void RestoreDefaultContext(TextBox textBox)
    {
        var hwnd = TopLevel.GetTopLevel(textBox)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var attached = ImmGetContext(hwnd);
        if (attached != IntPtr.Zero)
        {
            ImmReleaseContext(hwnd, attached);
            return;
        }

        ImmAssociateContextEx(hwnd, IntPtr.Zero, IACE_DEFAULT);
    }

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmAssociateContextEx(IntPtr hWnd, IntPtr hIMC, uint dwFlags);
}
