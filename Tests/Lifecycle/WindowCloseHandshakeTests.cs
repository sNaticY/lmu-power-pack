using LMUPowerPack.App;
using Xunit;

namespace LMUPowerPack.Tests.Lifecycle;

public sealed class WindowCloseHandshakeTests
{
    [Fact]
    public void Native_close_is_cancelled_until_managed_shutdown_allows_it()
    {
        Assert.True(Program.ShouldCancelNativeClose(closeAllowed: 0));
        Assert.False(Program.ShouldCancelNativeClose(closeAllowed: 1));
    }
}
