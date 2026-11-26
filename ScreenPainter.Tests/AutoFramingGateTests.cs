using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

/// <summary>
/// The gate in front of face detection. Guards against phone-sized or phone-shaped pictures
/// reaching the composition math, which used to crop, pan and enlarge them for no reason.
/// </summary>
public class AutoFramingGateTests
{
    private const int ScreenW = 1080;
    private const int ScreenH = 2400;

    private static AutoFramingOptions Options() => new();

    private static bool NeedsFraming(int w, int h, AutoFramingOptions? options = null)
        => AutoFramingGate.NeedsFraming(w, h, ScreenW, ScreenH, options ?? Options());

    [Fact]
    public void APhoneSizedPicture_NeedsNoFraming()
    {
        // The original regression: this picture was being cropped to 74% of its area.
        Assert.False(NeedsFraming(1080, 2400));
    }

    [Fact]
    public void APictureWithinTheSizeToleranceButOffShape_StillNeedsFraming()
    {
        // Inside the 20% size tolerance, but aspect 0.43478 vs 0.45 is 3.4% off, past the 3% shape allowance.
        Assert.True(NeedsFraming(1000, 2300));
    }

    [Fact]
    public void APictureWhoseWidthAndHeightTolerancesBothPassButWhoseShapeDoesNot_NeedsFraming()
    {
        // Audit regression: 1.20x and 0.80x of the surface passed the old size-only check, yet
        // aspect 0.675 vs 0.45 means a plain fill would discard a third of the picture.
        Assert.True(NeedsFraming(1296, 1920));
    }

    [Fact]
    public void APictureExactlyAtTheSizeTolerance_StaysAlreadyMatching()
    {
        // 1296/1080 = 2880/2400 = 1.20, exactly on the tolerance boundary.
        Assert.False(NeedsFraming(1296, 2880));
    }

    [Fact]
    public void APictureJustPastTheSizeTolerance_NeedsNoFraming()
    {
        // 1297/1080 > 1.20 fails the size tier, but the aspect is within 0.08%, so a fill is a pure downscale.
        Assert.False(NeedsFraming(1297, 2880));
    }

    [Fact]
    public void AHighResolutionPictureOfThePhoneShape_OnlyNeedsAScale()
    {
        // 2160x4800 is exactly the surface's 9:20.
        Assert.False(NeedsFraming(2160, 4800));
    }

    [Fact]
    public void AVeryLargePictureOfThePhoneShape_OnlyNeedsAScale()
    {
        // 4000/8889 = 0.45000 to five decimals: far outside the size tier, but the phone's shape.
        Assert.False(NeedsFraming(4000, 8889));
    }

    [Fact]
    public void ALandscapePictureCarryingThePortraitPixelCount_IsNotThePhoneSize()
    {
        // Why the size tier must not normalize orientation: the transposed size is a 2:1 crop waiting to happen.
        Assert.True(NeedsFraming(2400, 1080));
    }

    [Fact]
    public void APictureWhoseShapeIsFarOff_NeedsFraming()
    {
        Assert.True(NeedsFraming(4000, 3000));
    }

    [Fact]
    public void APictureJustOutsideTheShapeTolerance_NeedsFraming()
    {
        // 4000/8620 = 0.46404 vs 0.45: 3.12%, just past the 3% allowance.
        Assert.True(NeedsFraming(4000, 8620));
    }

    [Fact]
    public void APictureJustInsideTheShapeTolerance_OnlyNeedsAScale()
    {
        // 4000/8660 = 0.46189 vs 0.45: 2.64%, inside the 3% allowance.
        Assert.False(NeedsFraming(4000, 8660));
    }

    [Fact]
    public void Tolerances_AreDrivenByOptions()
    {
        var strictSize = new AutoFramingOptions { SizeToleranceRatio = 0.0 };

        // 1000/2300 = 0.43478 vs 0.45: 3.38%, outside the default 3% but inside 5%.
        Assert.True(NeedsFraming(1000, 2300, strictSize));

        var looseShape = new AutoFramingOptions
        {
            SizeToleranceRatio = 0.0,
            ShapeToleranceRatio = 0.05
        };
        Assert.False(NeedsFraming(1000, 2300, looseShape));
    }

    [Fact]
    public void AnExactSizeMatch_SurvivesAZeroSizeTolerance()
    {
        var exactOnly = new AutoFramingOptions { SizeToleranceRatio = 0.0 };
        Assert.False(NeedsFraming(1080, 2400, exactOnly));
    }

    [Fact]
    public void UnknownGeometry_FallsThroughToFraming()
    {
        // Unreadable dimensions must never be waved through as "already matches".
        Assert.True(AutoFramingGate.NeedsFraming(0, 2400, ScreenW, ScreenH, Options()));
        Assert.True(AutoFramingGate.NeedsFraming(1080, 0, ScreenW, ScreenH, Options()));
        Assert.True(AutoFramingGate.NeedsFraming(-1, -1, ScreenW, ScreenH, Options()));
        Assert.True(AutoFramingGate.NeedsFraming(1080, 2400, 0, 2400, Options()));
        Assert.True(AutoFramingGate.NeedsFraming(1080, 2400, ScreenW, 0, Options()));
    }

    [Fact]
    public void MissingOptions_FallBackToTheDocumentedTolerances()
    {
        Assert.False(AutoFramingGate.NeedsFraming(1080, 2400, ScreenW, ScreenH, null));
        Assert.False(AutoFramingGate.NeedsFraming(2160, 4800, ScreenW, ScreenH, null));
        Assert.True(AutoFramingGate.NeedsFraming(4000, 3000, ScreenW, ScreenH, null));
    }
}
