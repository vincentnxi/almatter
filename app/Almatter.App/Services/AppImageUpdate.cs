using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Almatter.App.Services;

/// <summary>
/// Self-update for the Linux AppImage: the counterpart of running the
/// Windows installer. The core has downloaded the new AppImage and checked
/// its Ed25519 signature (updates.rs); this puts it in place of the running
/// one and starts it.
///
/// The running AppImage can be replaced while it runs: the old file stays
/// readable by this process until it exits, and the new one takes its name
/// in a single rename, so the path never points at half a file — the menu
/// entry or shortcut the user made keeps working, now on the new version.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class AppImageUpdate
{
    /// <summary>
    /// Passed to the new copy: it waits for this one to be gone instead of
    /// handing over to it as a second launch would (see Program.Main).
    /// </summary>
    public const string AfterUpdateArgument = "--after-update";

    /// <summary>
    /// The AppImage this process was started from, or null when it wasn't —
    /// a build folder, a copy unpacked by hand. Only then can it update itself.
    /// </summary>
    public static string? Running { get; } = Find();

    private static string? Find()
    {
        // The AppImage runtime sets both before starting the app: APPIMAGE is
        // the file, APPDIR where it is mounted. Both are checked against what
        // the process really is, so a stray variable in a developer's shell
        // can't send an update over some other file.
        var image = Environment.GetEnvironmentVariable("APPIMAGE");
        var appDir = Environment.GetEnvironmentVariable("APPDIR");
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(image) || string.IsNullOrEmpty(appDir) || executable is null
            || !Path.IsPathFullyQualified(image)
            || !executable.StartsWith(appDir.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            // Through a link to the file itself: replacing the link would
            // leave the real file on the old version.
            var file = new FileInfo(image);
            var target = file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file.FullName;
            return File.Exists(target) ? target : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Puts <paramref name="verifiedPackage"/> in place of the running
    /// AppImage, with the same permissions, and starts it. Throws when any
    /// step fails — a folder the user can't write to, say — and the running
    /// copy is then left as it was.
    /// </summary>
    public static void InstallAndRestart(string verifiedPackage)
    {
        var target = Running ?? throw new InvalidOperationException("not running from an AppImage");
        var folder = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("the AppImage has no folder");
        var temporary = Path.Combine(folder, "." + Path.GetFileName(target) + ".update");
        try
        {
            // Removed first, then created afresh: whatever already had that
            // name (a link planted there, say) is never written through.
            File.Delete(temporary);
            File.Copy(verifiedPackage, temporary, overwrite: false);
            File.SetUnixFileMode(temporary, File.GetUnixFileMode(target) | UnixFileMode.UserExecute);
            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (IOException)
            {
            }
            throw;
        }

        KeepMountToThisProcess();
        var start = new ProcessStartInfo(target) { UseShellExecute = false };
        start.ArgumentList.Add(AfterUpdateArgument);
        using (Process.Start(start) ?? throw new InvalidOperationException("the new version did not start"))
        {
        }
    }

    /// <summary>
    /// Nothing open in this process may reach the new version. The AppImage
    /// runtime hands the app descriptors of its own — the mount folder (1023)
    /// and the pipe its FUSE helper watches to know when the app has ended —
    /// without close-on-exec, and .NET passes every such descriptor on to a
    /// process it starts. Inherited by the new version, they kept the old
    /// mount and its helper (some 14 MB) alive for as long as the new version
    /// ran: seen on Ubuntu 26.10, 2026-12-11. So every descriptor past
    /// standard input, output and error is marked close-on-exec just before
    /// the new version starts. This process is about to quit and starts
    /// nothing else, so nothing here depends on passing them on.
    /// </summary>
    private static void KeepMountToThisProcess()
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                if (int.TryParse(Path.GetFileName(entry), out var descriptor) && descriptor > 2)
                {
                    // One already closed (the listing's own, say) just fails: harmless.
                    fcntl(descriptor, F_SETFD, FD_CLOEXEC);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The update goes ahead: the cost is only the old mount lingering.
            Diagnostics.CrashLogger.Write("update: could not keep the old mount from the new version", ex);
        }
    }

    private const int F_SETFD = 2;
    private const int FD_CLOEXEC = 1;

    // fcntl is variadic; with one int after the command, the x86-64 and
    // arm64 Linux calling conventions pass it exactly like a fixed argument.
    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int descriptor, int command, int argument);
}
