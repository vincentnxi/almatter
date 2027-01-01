using Almatter.App.Views;

namespace Almatter.App.Tests;

public class SoftCaretTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(459, 1)]
    [InlineData(580, 0.5)]
    [InlineData(700, 0)]
    [InlineData(949, 0)]
    [InlineData(1075, 0.5)]
    [InlineData(1200, 1)]
    public void FadesOutAndBackWithoutAJump(double at, double expected) =>
        Assert.Equal(expected, SoftCaret.OpacityAt(at), 2);
}
