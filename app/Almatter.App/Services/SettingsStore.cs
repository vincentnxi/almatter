using System;
using System.IO;
using System.Text.Json;
using Almatter.App.Models;

namespace Almatter.App.Services;

/// <summary>Loads/saves AppSettings as JSON under %LOCALAPPDATA%\Almatter, mirroring CrashLogger's layout.</summary>
internal static class SettingsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Almatter",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            var json = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize(json, StorageJsonContext.Default.AppSettings);
            if (loaded is not null)
            {
                Upgrade(loaded);
                return loaded;
            }
        }
        catch
        {
            // Missing file, corrupt JSON, first run — fall back to defaults.
        }
        return new AppSettings();
    }

    /// <summary>Brings values saved by an older version, or edited by hand, in line with this one.</summary>
    internal static void Upgrade(AppSettings settings)
    {
        // The size is free now, so old saved values (13, 14,5, 16,5…)
        // are kept as they are; only out-of-range or hand-edited
        // garbage is pulled back between the picker's bounds.
        settings.MessageFontSize = AppSettings.ClampMessageFontSize(settings.MessageFontSize);

        // Crème (10) was replaced by Papier, its calmer successor: whoever
        // had picked it gets the new one rather than being dropped back to
        // Almatter's own palette.
        if ((int)settings.NamedTheme == RetiredCreme)
        {
            settings.NamedTheme = AppNamedTheme.Papier;
        }

        // A number this version has no colours for (hand edit, newer
        // version) goes back to the default rather than being kept around.
        settings.AutumnAccent = AutumnAccents.Known(settings.AutumnAccent);

        // Same for a sound: an unknown number would otherwise mean silence.
        if (!Enum.IsDefined(settings.NotificationSound))
        {
            settings.NotificationSound = AppNotificationSound.Default;
        }
    }

    /// <summary>The number Crème was saved under, before Papier replaced it.</summary>
    internal const int RetiredCreme = 10;

    public static void Save(AppSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(settings, StorageJsonContext.Default.AppSettings));
        }
        catch
        {
            // Persisting preferences must never crash the app.
        }
    }
}
