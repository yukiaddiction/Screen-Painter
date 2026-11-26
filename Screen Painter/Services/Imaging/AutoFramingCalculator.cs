using System;
using System.Collections.Generic;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Pure composition math: turns detected faces plus the phone's real wallpaper surface size into a
/// completed <see cref="ImageFramingConfig"/>. The crop is pan-only, so every pixel the photographer
/// shot stays in the result.
/// </summary>
public static class AutoFramingCalculator
{
    /// <summary>
    /// The subject band: the union of the qualifying faces, extended downward by
    /// <see cref="AutoFramingOptions.TorsoExtendRatio"/>. All values are normalized against the
    /// image the faces were measured on.
    /// </summary>
    public sealed class SubjectBand
    {
        public double Left { get; init; }
        public double Top { get; init; }
        public double Right { get; init; }
        public double Bottom { get; init; }

        public double Height { get; init; }
        public double CenterX => (Left + Right) / 2.0;
        public double CenterY => (Top + Bottom) / 2.0;
    }

    /// <summary>
    /// Computes the auto-framed configuration, or <c>null</c> when the caller should keep the
    /// incoming configuration untouched (bad geometry, or no usable face). Only the offsets and the
    /// user's own zoom are meaningful here; the returned scale is the plain fill ratio.
    /// </summary>
    public static ImageFramingConfig? Compute(
        int imageWidth,
        int imageHeight,
        int targetWidth,
        int targetHeight,
        ImageFramingConfig baseConfig,
        IReadOnlyList<FaceBox>? faces,
        AutoFramingOptions options)
    {
        if (baseConfig == null || options == null)
            return null;

        if (imageWidth <= 0 || imageHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return null;

        var band = SelectSubjects(faces, imageWidth, imageHeight, options);
        if (band == null)
            return null;

        double imageW = imageWidth;
        double imageH = imageHeight;
        double targetW = targetWidth;
        double targetH = targetHeight;

        // The crop scale the phone resolution actually requires to fill the wallpaper surface.
        double baseFillScale = Math.Max(targetW / imageW, targetH / imageH);
        if (baseFillScale <= 0)
            return null;

        // Fill is both the floor and the ceiling. Above it the picture would be cropped tighter
        // than covering the screen requires, which throws away picture for a framing that panning
        // can usually reach anyway; below it a screen edge would show through. The user's own zoom
        // stays a fine-tune multiplier on top of that, exactly as it was, so a hand-set zoom still
        // magnifies the framing the editor previewed.
        //
        // A non-finite zoom (NaN or infinity, which a hand-edited or corrupted config can carry)
        // would poison every later computation and reach the wallpaper service as a NaN matrix, so
        // it is treated as "no zoom" rather than propagated.
        double zoom = 1.0;
        if (double.IsFinite(baseConfig.Scale) && baseConfig.Scale > 1.0)
            zoom = baseConfig.Scale;

        double scale = baseFillScale * zoom;

        double scaledW = imageW * scale;
        double scaledH = imageH * scale;

        // Placement is computed as an absolute top-left for the scaled image, but the contract with
        // the wallpaper service is relative: it centres the scaled image first and then adds the
        // offset (see ApplyDeviceFullScreenFraming). Subtracting that centring term here is what
        // makes the two agree.
        double centredX = (targetW - scaledW) / 2.0;
        double centredY = (targetH - scaledH) / 2.0;

        // Horizontal placement follows the subject sideways — the axis a portrait surface almost
        // always has room on.
        double placedX = PanToClear(
            band.Left * imageW * scale,
            band.Right * imageW * scale,
            targetW,
            scaledW,
            options.EdgeMarginRatio,
            centredX);

        // Vertical placement is asked for by the head alone, and only once the subject has come
        // within the headroom of an edge. A head that already clears both edges is not chased onto
        // a fixed line: that bias moved pictures which needed nothing.
        double placedY = PanToClear(
            band.Top * imageH * scale,
            band.Bottom * imageH * scale,
            targetH,
            scaledH,
            options.TopMarginRatio,
            centredY);

        return new ImageFramingConfig
        {
            // The service multiplies this by its own baseFillScale, so hand back the ratio.
            Scale = scale / baseFillScale,
            // The user's manual offset stays a pure fine-tune on top of the computed placement.
            OffsetX = (placedX - centredX) + baseConfig.OffsetX,
            OffsetY = (placedY - centredY) + baseConfig.OffsetY
        };
    }

    /// <summary>
    /// The offset that brings <paramref name="nearPx"/>..<paramref name="farPx"/> just inside the
    /// screen, starting from <paramref name="centred"/> and clamped so the picture still covers the
    /// surface.
    /// </summary>
    private static double PanToClear(
        double nearPx,
        double farPx,
        double target,
        double scaled,
        double marginRatio,
        double centred)
    {
        // How much of the picture hangs over the surface, as a negative offset. Floating-point
        // multiplication can land the scaled picture one representable step short of the surface
        // (562 * 2400/562 == 2399.9999999999995), which made this a *positive* sliver and turned
        // Math.Clamp(offset, coverageMin, 0.0) into a throw: "min > max". The sliver is geometry
        // noise, not a crop that could be given back, so it is never a valid lower bound.
        double coverageMin = Math.Min(0.0, target - scaled);
        double margin = Math.Max(0.0, marginRatio) * target;

        if (farPx - nearPx > target - (2 * margin))
            return Math.Clamp((target - nearPx - farPx) / 2.0, coverageMin, 0.0);

        // Where the picture already sits. A subject that clears both edges keeps it exactly.
        double offset = centred;

        // Too close to (or past) the leading edge: move in by the overhang. A subject that fits the
        // safe zone cannot violate both edges at once, so one branch is always enough.
        if (nearPx + offset < margin)
            offset = margin - nearPx;
        else if (farPx + offset > target - margin)
            offset = target - margin - farPx;

        return Math.Clamp(offset, coverageMin, 0.0);
    }

    /// <summary>
    /// Picks the subject band: the union of every face that clears the confidence floor and is a
    /// comparable size to the largest one, extended below the tallest face by
    /// <see cref="AutoFramingOptions.TorsoExtendRatio"/> so the head-and-torso read is preserved.
    /// </summary>
    public static SubjectBand? SelectSubjects(
        IReadOnlyList<FaceBox>? faces,
        int imageWidth,
        int imageHeight,
        AutoFramingOptions options)
    {
        if (faces == null || faces.Count == 0 || options == null)
            return null;

        if (imageWidth <= 0 || imageHeight <= 0)
            return null;

        // The anchor is the largest face: the subject the picture is most likely about.
        FaceBox? primary = null;
        foreach (var face in faces)
        {
            if (face == null || !face.IsValid)
                continue;

            if (face.Confidence < options.MinConfidence)
                continue;

            if (primary == null || face.Area > primary.Area)
                primary = face;
        }

        if (primary == null)
            return null;

        double areaFloor = primary.Area * Math.Clamp(options.RelativeFaceAreaRatio, 0.0, 1.0);

        double left = 1.0;
        double top = 1.0;
        double right = 0.0;
        double bottom = 0.0;
        double tallest = 0.0;
        bool any = false;

        foreach (var face in faces)
        {
            if (face == null || !face.IsValid)
                continue;

            if (face.Confidence < options.MinConfidence)
                continue;

            if (face.Area < areaFloor)
                continue;

            if (face.X < left) left = face.X;
            if (face.Y < top) top = face.Y;
            if (face.X + face.Width > right) right = face.X + face.Width;
            if (face.Bottom > bottom) bottom = face.Bottom;
            if (face.Height > tallest) tallest = face.Height;
            any = true;
        }

        if (!any || right <= left || bottom <= top)
            return null;

        // The subject continues below the faces: shoulders and any held prop or gesture.
        double bandBottom = Math.Min(bottom + (tallest * Math.Max(0.0, options.TorsoExtendRatio)), 1.0);

        return new SubjectBand
        {
            Left = Math.Max(0.0, left),
            Top = Math.Max(0.0, top),
            Right = Math.Min(1.0, right),
            Bottom = Math.Max(bottom, bandBottom),
            Height = Math.Max(bottom, bandBottom) - Math.Max(0.0, top)
        };
    }
}
