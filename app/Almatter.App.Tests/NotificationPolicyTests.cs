using Almatter.App.Models;
using Almatter.App.ViewModels;
using Xunit;

namespace Almatter.App.Tests;

public class NotificationPolicyTests
{
    [Theory]
    [InlineData(PresenceStatus.Online)]
    [InlineData(PresenceStatus.Away)]
    [InlineData(PresenceStatus.Offline)]
    public void A_message_elsewhere_notifies_unless_do_not_disturb(PresenceStatus status) =>
        Assert.True(MainViewModel.ShouldNotify(isAlreadyReading: false, isMuted: false, status));

    [Fact]
    public void Do_not_disturb_silences_every_notification() =>
        Assert.False(MainViewModel.ShouldNotify(isAlreadyReading: false, isMuted: false, PresenceStatus.DoNotDisturb));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Reading_the_channel_or_a_muted_channel_stays_quiet(bool isAlreadyReading, bool isMuted) =>
        Assert.False(MainViewModel.ShouldNotify(isAlreadyReading, isMuted, PresenceStatus.Online));
}
