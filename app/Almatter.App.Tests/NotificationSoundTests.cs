using System;
using System.IO;
using System.Text;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.Tests;

public class NotificationSoundTests
{
    [Fact]
    public void AnUnknownSavedSoundFallsBackToTheDefault()
    {
        var settings = new AppSettings { NotificationSound = (AppNotificationSound)99 };
        SettingsStore.Upgrade(settings);
        Assert.Equal(AppNotificationSound.Default, settings.NotificationSound);
    }

    [Fact]
    public void AKnownSoundIsKept()
    {
        var settings = new AppSettings { NotificationSound = AppNotificationSound.Chime };
        SettingsStore.Upgrade(settings);
        Assert.Equal(AppNotificationSound.Chime, settings.NotificationSound);
    }

    [Fact]
    public void TheDefaultHasNoFileOfItsOwn() =>
        Assert.Null(NotificationSounds.FileName(AppNotificationSound.Default));

    /// <summary>Every sound of Almatter's own is in Assets/Sounds, as a 16-bit PCM WAV that PlaySound and the Linux players read.</summary>
    [Fact]
    public void EveryOwnSoundIsAPlayableWavFile()
    {
        var folder = SoundsFolder();
        foreach (var sound in Enum.GetValues<AppNotificationSound>())
        {
            if (sound == AppNotificationSound.Default)
            {
                continue;
            }
            var name = NotificationSounds.FileName(sound);
            Assert.NotNull(name);
            var bytes = File.ReadAllBytes(Path.Combine(folder, name));
            Assert.True(bytes.Length > 44, $"{name} is too short to be a WAV file");
            Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
            Assert.Equal(1, BitConverter.ToInt16(bytes, 20));   // PCM
            Assert.Equal(16, BitConverter.ToInt16(bytes, 34));  // bits per sample
        }
    }

    private static string SoundsFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Almatter.App", "Assets", "Sounds");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new DirectoryNotFoundException("Almatter.App/Assets/Sounds");
    }
}
