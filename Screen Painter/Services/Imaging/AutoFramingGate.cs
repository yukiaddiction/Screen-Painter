using System;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The cheap gate in front of face detection: a picture already at the phone's size or shape needs
/// no analysis at all, so the detector is skipped and the plain fill crop is applied as it is.
/// </summary>
public static class AutoFramingGate
{
    /// <summary>Fallback size tolerance when no options are supplied.</summary>
    public const double DefaultSizeToleranceRatio = AutoFramingOptions.DefaultSizeToleranceRatio;

    /// <summary>Fallback shape tolerance when no options are supplied.</summary>
    public const double DefaultShapeToleranceRatio = AutoFramingOptions.DefaultShapeToleranceRatio;

    /// <summary>
    /// True when the source does not already suit the wallpaper surface and has to be decided by
    /// face detection. The tolerances differ because size promises no resampling at all, while shape
    /// only promises that the plain fill crop is a uniform downscale.
    /// </summary>
    /// <param name="sourceWidth">The picture's real pixel width, in its own orientation.</param>
    /// <param name="sourceHeight">The picture's real pixel height, in its own orientation.</param>
    /// <param name="targetWidth">The wallpaper surface width, already normalized to portrait.</param>
    /// <param name="targetHeight">The wallpaper surface height, already normalized to portrait.</param>
    /// <param name="options">Tunables; <c>null</c> falls back to the built-in tolerances.</param>
    public static bool NeedsFraming(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        AutoFramingOptions? options)
    {
        // Unknown geometry fails open. Falling through to detection is always safe, while claiming
        // "already matches" on a guess would leave a picture unframed that needed framing.
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return true;

        double sizeTolerance = Math.Clamp(
            options?.SizeToleranceRatio ?? DefaultSizeToleranceRatio, 0.0, 1.0);
        double shapeTolerance = Math.Clamp(
            options?.ShapeToleranceRatio ?? DefaultShapeToleranceRatio, 0.0, 1.0);

        // Compared against the surface in the source's own orientation, deliberately not
        // portrait-normalized. A landscape picture that happens to carry a portrait phone's pixel
        // count is not "the phone's size" — it is a 2:1 crop waiting to happen.
        double sourceAspect = (double)sourceWidth / sourceHeight;
        double targetAspect = (double)targetWidth / targetHeight;

        // "Already matches" promises that nothing needs resampling, so it has to hold in shape as
        // well as in size. Size alone waved through pictures like 1296x1920 on a 1080x2400 surface:
        // both dimensions inside the 20% tolerance, shape 50% off, so the plain fill crop threw
        // away a third of the picture while the gate had promised no framing was needed.
        if (Within(sourceWidth, targetWidth, sizeTolerance) &&
            Within(sourceHeight, targetHeight, sizeTolerance) &&
            Within(sourceAspect, targetAspect, shapeTolerance))
        {
            return false;
        }

        if (Within(sourceAspect, targetAspect, shapeTolerance))
            return false;

        return true;
    }

    /// <summary>True when <paramref name="value"/> is within a relative tolerance of the reference.</summary>
    private static bool Within(double value, double reference, double tolerance)
    {
        if (reference <= 0)
            return false;

        return Math.Abs(value - reference) / reference <= tolerance;
    }
}
