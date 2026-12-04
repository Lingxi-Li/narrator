using Narrator.App.UI;
using Xunit;

namespace Narrator.App.Tests;

public sealed class TrayIconFactoryTests
{
    [Fact]
    public void CreateDefaultIcon_ReturnsValid32x32IconAndDisposesCleanly()
    {
        using Icon icon = TrayIconFactory.CreateDefaultIcon();

        Assert.NotNull(icon);
        Assert.Equal(32, icon.Width);
        Assert.Equal(32, icon.Height);
        Assert.NotEqual(IntPtr.Zero, icon.Handle);
    }
}
