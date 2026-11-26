using System;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Cheap gate in front of face detection: a picture already shaped like the phone needs no
/// analysis, so the detector is skipped and the plain fill crop is applied as is.
/// </summary>
public static class AutoFramingGate
{
    public const double DefaultSizeToleranceRatio = AutoFramingOptions.DefaultSizeToleranceRatio;

    public const double DefaultShapeToleranceRatio = AutoFramingOptions.DefaultShapeToleranceRatio;

    /// <summary>
    /// True when the source must go through face detection. Only a matching aspect ratio skips it,
    /// since size alone (e.g. 1296x1920 on 1080x2400) still lets the fill crop discard a third of the picture.
    /// </summary>
    public static bool NeedsFraming(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        AutoFramingOptions? options)
    {
        // Unknown geometry fails open: detecting needlessly is safe, skipping on a guess is not.
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return true;

        double sizeTolerance = Math.Clamp(
            options?.SizeToleranceRatio ?? DefaultSizeToleranceRatio, 0.0, 1.0);
        double shapeTolerance = Math.Clamp(
            options?.ShapeToleranceRatio ?? DefaultShapeToleranceRatio, 0.0, 1.0);

        // Aspects are compared in the source's own orientation, not portrait-normalized: a landscape
        // picture with a portrait phone's pixel count is still a heavy crop waiting to happen.
        double sourceAspect = (double)sourceWidth / sourceHeight;
        double targetAspect = (double)targetWidth / targetHeight;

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

    private static bool Within(double value, double reference, double tolerance)
    {
        if (reference <= 0)
            return false;

        // Relative difference: |value - reference| as a fraction of the reference.
        return Math.Abs(value - reference) / reference <= tolerance;
    }
}
