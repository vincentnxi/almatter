using System;
using System.IO;

namespace Almatter.App.Services;

/// <summary>
/// Where the app keeps its own files: the saved sessions, the settings, the
/// logs. %LOCALAPPDATA%\Almatter (the same path on Linux, under the XDG data
/// folder .NET maps it to).
///
/// A Debug build started with ALMATTER_DEV_PROFILE set uses that folder
/// instead — and the core its "data" subfolder, the single-instance guard a
/// name of its own — so a development copy runs beside the installed one
/// without reading, migrating or locking its data. A Release build ignores
/// the variable: nothing outside the app can move where it keeps sessions.
/// </summary>
internal static class AppFolders
{
    public static string Local { get; } = Compute();

    /// <summary>The development profile in use, or null (always null in a Release build).</summary>
    public static string? DevProfile
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("ALMATTER_DEV_PROFILE") is { Length: > 0 } dev ? dev : null;
#else
            return null;
#endif
        }
    }

    private static string Compute() =>
        DevProfile is { } dev
            ? Path.Combine(dev, "app")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Almatter");
}
