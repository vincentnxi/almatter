using System.Text.Json;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.Tests;

public class ServerSettingsTests
{
    /// <summary>
    /// The channel reopened is the one of the server shown. The single value
    /// kept before several servers could be saved stands in only until a
    /// server has its own: a server added later must not be handed it.
    /// </summary>
    [Fact]
    public void EachServerReopensItsOwnChannel()
    {
        var settings = new AppSettings { LastChannelId = "from-before" };
        Assert.Equal("from-before", settings.LastChannelFor("first"));

        settings.RememberLastChannel("first", "c1");
        Assert.Equal("c1", settings.LastChannelFor("first"));
        Assert.Equal("", settings.LastChannelFor("added-later"));

        settings.RememberLastChannel("added-later", "c2");
        Assert.Equal("c1", settings.LastChannelFor("first"));
        Assert.Equal("c2", settings.LastChannelFor("added-later"));
    }

    /// <summary>Remembering a channel raises the change that gets the settings written.</summary>
    [Fact]
    public void RememberingAChannelAsksForASave()
    {
        var settings = new AppSettings();
        var raised = 0;
        settings.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(AppSettings.LastChannelIds) ? 1 : 0;
        settings.RememberLastChannel("a", "c1");
        settings.RememberLastChannel("a", "c1");
        Assert.Equal(1, raised);
    }

    /// <summary>The per-server channels survive a round trip through the settings file.</summary>
    [Fact]
    public void LastChannelsRoundTrip()
    {
        var settings = new AppSettings();
        settings.RememberLastChannel("a1b2", "c1");
        var json = JsonSerializer.Serialize(settings, StorageJsonContext.Default.AppSettings);
        var back = JsonSerializer.Deserialize(json, StorageJsonContext.Default.AppSettings)!;
        Assert.Equal("c1", back.LastChannelFor("a1b2"));
    }

    /// <summary>
    /// A record from before several servers could be saved held one session;
    /// it must still read as one, so the update needs no new sign-in.
    /// </summary>
    [Fact]
    public void ASingleSessionFromBeforeStillReads()
    {
        var old = """{"BaseUrl":"https://chat.example.com","Token":"t","User":{"id":"u1","username":"vincent"}}""";
        var asList = JsonSerializer.Deserialize(old, StorageJsonContext.Default.SavedSessions);
        Assert.NotNull(asList);
        Assert.Empty(asList.Servers);
        var single = JsonSerializer.Deserialize(old, StorageJsonContext.Default.Session);
        Assert.Equal("https://chat.example.com", single!.BaseUrl);
        Assert.Equal("", single.AccountId);
    }

    [Fact]
    public void NewAccountIdsSuitTheCore()
    {
        var id = SessionStore.NewAccountId();
        Assert.Matches("^[0-9a-f]{16}$", id);
        Assert.NotEqual(id, SessionStore.NewAccountId());
    }
}
