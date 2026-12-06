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

    [Fact]
    public void CreateSpeakingIcon_ReturnsValid32x32GreenIconDistinctFromDefault()
    {
        using Icon defaultIcon = TrayIconFactory.CreateDefaultIcon();
        using Icon speakingIcon = TrayIconFactory.CreateSpeakingIcon();

        Assert.Equal(32, speakingIcon.Width);
        Assert.Equal(32, speakingIcon.Height);
        Assert.NotEqual(IntPtr.Zero, speakingIcon.Handle);

        using Bitmap defaultBitmap = defaultIcon.ToBitmap();
        using Bitmap speakingBitmap = speakingIcon.ToBitmap();

        // Sample an interior background pixel outside the white speaker glyph.
        Color defaultPixel = defaultBitmap.GetPixel(16, 4);
        Color speakingPixel = speakingBitmap.GetPixel(16, 4);

        Assert.True(defaultPixel.B > defaultPixel.G, $"Expected blue default background pixel, got {defaultPixel}.");
        Assert.True(speakingPixel.G > speakingPixel.B && speakingPixel.G > speakingPixel.R, $"Expected green speaking background pixel, got {speakingPixel}.");
    }

    [Fact]
    public void CreateCheckingIcon_ReturnsValid32x32AmberYellowIconDistinctFromOtherIcons()
    {
        using Icon defaultIcon = TrayIconFactory.CreateDefaultIcon();
        using Icon speakingIcon = TrayIconFactory.CreateSpeakingIcon();
        using Icon checkingIcon = TrayIconFactory.CreateCheckingIcon();
        using Icon errorIcon = TrayIconFactory.CreateErrorIcon();

        Assert.Equal(32, checkingIcon.Width);
        Assert.Equal(32, checkingIcon.Height);
        Assert.NotEqual(IntPtr.Zero, checkingIcon.Handle);

        using Bitmap defaultBitmap = defaultIcon.ToBitmap();
        using Bitmap speakingBitmap = speakingIcon.ToBitmap();
        using Bitmap checkingBitmap = checkingIcon.ToBitmap();
        using Bitmap errorBitmap = errorIcon.ToBitmap();

        Color defaultPixel = defaultBitmap.GetPixel(16, 4);
        Color speakingPixel = speakingBitmap.GetPixel(16, 4);
        Color checkingPixel = checkingBitmap.GetPixel(16, 4);
        Color errorPixel = errorBitmap.GetPixel(16, 4);

        Assert.True(
            checkingPixel.R > checkingPixel.G && checkingPixel.G > checkingPixel.B,
            $"Expected amber-yellow checking background pixel, got {checkingPixel}.");
        Assert.NotEqual(defaultPixel, checkingPixel);
        Assert.NotEqual(speakingPixel, checkingPixel);
        Assert.NotEqual(errorPixel, checkingPixel);
    }

    [Fact]
    public void CreateErrorIcon_ReturnsValid32x32RedIconDistinctFromDefaultAndSpeaking()
    {
        using Icon defaultIcon = TrayIconFactory.CreateDefaultIcon();
        using Icon speakingIcon = TrayIconFactory.CreateSpeakingIcon();
        using Icon errorIcon = TrayIconFactory.CreateErrorIcon();

        Assert.Equal(32, errorIcon.Width);
        Assert.Equal(32, errorIcon.Height);
        Assert.NotEqual(IntPtr.Zero, errorIcon.Handle);

        using Bitmap defaultBitmap = defaultIcon.ToBitmap();
        using Bitmap speakingBitmap = speakingIcon.ToBitmap();
        using Bitmap errorBitmap = errorIcon.ToBitmap();

        Color defaultPixel = defaultBitmap.GetPixel(16, 4);
        Color speakingPixel = speakingBitmap.GetPixel(16, 4);
        Color errorPixel = errorBitmap.GetPixel(16, 4);

        Assert.True(errorPixel.R > errorPixel.G && errorPixel.R > errorPixel.B, $"Expected red error background pixel, got {errorPixel}.");
        Assert.NotEqual(defaultPixel, errorPixel);
        Assert.NotEqual(speakingPixel, errorPixel);
    }
}
