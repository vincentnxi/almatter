using System.Collections.Generic;
using Almatter.App.Services;

namespace Almatter.App.Tests;

public class LinuxInputMethodTests
{
    private static bool UseBridge(params (string Name, string Value)[] variables)
    {
        var environment = new Dictionary<string, string>();
        foreach (var (name, value) in variables)
        {
            environment[name] = value;
        }
        return LinuxInputMethod.UseBridge(name => environment.GetValueOrDefault(name));
    }

    /// <summary>A French GNOME session (IBus announced everywhere): no bridge, so dead keys type.</summary>
    [Fact]
    public void FrenchSessionWithIBusTypesOnItsOwn()
    {
        Assert.False(UseBridge(("LANG", "fr_FR.UTF-8"), ("XMODIFIERS", "@im=ibus"), ("QT_IM_MODULE", "ibus")));
    }

    [Theory]
    [InlineData("zh_CN.UTF-8")]
    [InlineData("ja_JP.UTF-8")]
    [InlineData("ko_KR.UTF-8")]
    [InlineData("vi_VN.UTF-8")]
    public void LanguagesTypedThroughAnInputMethodKeepIt(string locale)
    {
        Assert.True(UseBridge(("LANG", locale)));
    }

    /// <summary>LC_ALL, then LC_CTYPE, decide over LANG.</summary>
    [Fact]
    public void TheLocaleForCharactersWins()
    {
        Assert.True(UseBridge(("LANG", "fr_FR.UTF-8"), ("LC_CTYPE", "ja_JP.UTF-8")));
        Assert.False(UseBridge(("LANG", "ja_JP.UTF-8"), ("LC_ALL", "fr_FR.UTF-8")));
    }

    [Fact]
    public void AnExplicitChoiceWins()
    {
        Assert.True(UseBridge(("LANG", "fr_FR.UTF-8"), ("AVALONIA_IM_MODULE", "ibus")));
        Assert.False(UseBridge(("LANG", "ja_JP.UTF-8"), ("AVALONIA_IM_MODULE", "none")));
    }

    [Fact]
    public void NoLocaleMeansNoBridge()
    {
        Assert.False(UseBridge());
    }
}
