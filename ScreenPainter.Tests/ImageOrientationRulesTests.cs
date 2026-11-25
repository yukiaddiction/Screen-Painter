using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

/// <summary>
/// EXIF orientation as arithmetic. The defect: phone cameras store portrait photos as landscape
/// pixels plus an orientation tag, and the app decoded them without looking at the tag, so
/// thumbnails, detection and the applied wallpaper all showed the picture on its side.
/// </summary>
public class ImageOrientationRulesTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    public void SwapsDimensions_OnlyForQuarterTurns(int orientation, bool expected)
        => Assert.Equal(expected, ImageOrientationRules.SwapsDimensions(orientation));

    [Theory]
    [InlineData(1, 0f)]
    [InlineData(3, 180f)]
    [InlineData(6, 90f)]
    [InlineData(8, 270f)]
    public void RotationDegrees_MatchesTheStoredRotation(int orientation, float expected)
        => Assert.Equal(expected, ImageOrientationRules.RotationDegrees(orientation));

    [Fact]
    public void ApplyToSize_PortraitPhotoStoredLandscape_ReportsPortrait()
    {
        var (width, height) = ImageOrientationRules.ApplyToSize(4000, 3000, 6);

        Assert.Equal(3000, width);
        Assert.Equal(4000, height);
    }

    [Fact]
    public void ApplyToSize_UprightPhotoIsUnchanged()
    {
        var (width, height) = ImageOrientationRules.ApplyToSize(1080, 2400, 1);

        Assert.Equal(1080, width);
        Assert.Equal(2400, height);
    }
}
