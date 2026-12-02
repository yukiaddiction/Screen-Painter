using System;
using System.Collections.Generic;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Pure composition math: combines multi-cue visual attention profiles with saliency-gated face
/// detections to compute a pan-only <see cref="ImageFramingConfig"/> for the wallpaper surface.
/// Never zooms in past the plain cover-fill scale (unless the caller's base config requests zoom)
/// and always clamps offsets so the picture covers the screen with no black bars.
/// </summary>
public static class AutoFramingCalculator
{
    /// <summary>Union of the qualifying faces extended down over the torso, normalized to the measured image.</summary>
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
    /// Computes auto-framing from a full <see cref="FaceDetectionResult"/> carrying optional visual
    /// attention profiles and/or face detections.
    /// </summary>
    public static ImageFramingConfig? Compute(
        int imageWidth,
        int imageHeight,
        int targetWidth,
        int targetHeight,
        ImageFramingConfig baseConfig,
        FaceDetectionResult? detection,
        AutoFramingOptions options)
    {
        if (detection == null || !detection.IsUsable)
            return null;

        return Compute(
            imageWidth,
            imageHeight,
            targetWidth,
            targetHeight,
            baseConfig,
            detection.Faces,
            detection.HorizontalProfile,
            detection.VerticalProfile,
            options);
    }

    /// <summary>
    /// Face-only overload kept for callers and tests without pixel attention profiles.
    /// </summary>
    public static ImageFramingConfig? Compute(
        int imageWidth,
        int imageHeight,
        int targetWidth,
        int targetHeight,
        ImageFramingConfig baseConfig,
        IReadOnlyList<FaceBox>? faces,
        AutoFramingOptions options)
        => Compute(imageWidth, imageHeight, targetWidth, targetHeight, baseConfig, faces, null, null, options);

    /// <summary>
    /// Full hybrid entry point: fuses visual attention profiles (when available) with saliency-gated
    /// face boosts and selects the optimal pan-only crop window along any axis with cover-fill slack.
    /// </summary>
    public static ImageFramingConfig? Compute(
        int imageWidth,
        int imageHeight,
        int targetWidth,
        int targetHeight,
        ImageFramingConfig baseConfig,
        IReadOnlyList<FaceBox>? faces,
        float[]? horizontalProfile,
        float[]? verticalProfile,
        AutoFramingOptions options)
    {
        if (baseConfig == null || options == null)
            return null;

        if (imageWidth <= 0 || imageHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return null;

        bool hasProfiles = horizontalProfile is { Length: > 0 } && verticalProfile is { Length: > 0 };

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

        // Lowest legal offset per axis. Capped at 0 because float rounding can leave scaled a hair
        // under target (562 * 2400/562 == 2399.9999999999995), which would make min > max.
        double coverageMinX = Math.Min(0.0, targetW - scaledW);
        double coverageMinY = Math.Min(0.0, targetH - scaledH);

        double placedX;
        double placedY;

        if (hasProfiles)
        {
            var hProfile = ToSanitizedDoubleArray(horizontalProfile!);
            var vProfile = ToSanitizedDoubleArray(verticalProfile!);
            ApplyValidatedFaceBoost(hProfile, vProfile, faces, imageWidth, imageHeight, options);

            placedX = PlaceAxis(hProfile, targetW, scaledW, centredX, coverageMinX, isVertical: false, options);
            placedY = PlaceAxis(vProfile, targetH, scaledH, centredY, coverageMinY, isVertical: true, options);
        }
        else
        {
            var placement = PlaceFacesAnalytically(
                faces, imageWidth, imageHeight, targetW, targetH, scaledW, scaledH,
                centredX, centredY, coverageMinX, coverageMinY, options);
            if (placement == null)
                return null;

            (placedX, placedY) = placement.Value;
        }

        return new ImageFramingConfig
        {
            // The service multiplies this by its own baseFillScale, so hand back the ratio.
            Scale = scale / baseFillScale,
            // The user's manual offset stays a pure fine-tune on top of the computed placement.
            OffsetX = (placedX - centredX) + baseConfig.OffsetX,
            OffsetY = (placedY - centredY) + baseConfig.OffsetY
        };
    }

    private static double PlaceAxis(
        double[] profile,
        double target,
        double scaled,
        double centred,
        double coverageMin,
        bool isVertical,
        AutoFramingOptions options)
    {
        // No meaningful slack along this axis: keep exact centred coverage.
        if (scaled <= target + 0.5)
            return Math.Clamp(centred, coverageMin, 0.0);

        double cropFraction = Math.Clamp(target / scaled, 0.0, 1.0);
        double cropStart = SelectOptimalCropStart(profile, cropFraction, isVertical, options);
        return Math.Clamp(-(cropStart * scaled), coverageMin, 0.0);
    }

    /// <summary>
    /// Scores candidate cover-fill windows over a 1D attention profile using continuous fractional
    /// bin integration (avoiding coarse-bin drift on ultra-wide panoramas):
    /// 1) Captured attention weighted by an inner safe-zone composition kernel (no bezel-pinning),
    /// 2) Boundary-cut penalty against slicing right through high-attention character/head peaks,
    /// 3) Gentle center inertia plus a stability deadzone so already-centred images stay untouched.
    /// </summary>
    internal static double SelectOptimalCropStart(
        double[] profile,
        double cropFraction,
        bool isVertical,
        AutoFramingOptions options)
    {
        int n = profile.Length;
        double maxStart = Math.Max(0.0, 1.0 - cropFraction);
        double centeredStart = maxStart / 2.0;
        if (n <= 1 || maxStart <= 1e-6)
            return centeredStart;

        double total = 0.0;
        for (int i = 0; i < n; i++)
            total += profile[i];

        if (total <= 1e-6)
            return centeredStart;

        double mean = total / n;
        double cutWeight = Math.Max(0.0, options.BoundaryCutPenaltyWeight);
        double centerBiasWeight = Math.Max(0.0, options.CenterBiasWeight);
        double minGain = Math.Max(0.0, options.MinScoreGainToPan);

        // Adaptive search grid: finer steps on very wide/tall crops so a narrow viewport never skips a subject.
        int steps = Math.Clamp((int)Math.Ceiling(maxStart * Math.Max(n * 2, 160)), 64, 320);

        double ScoreWindow(double start)
        {
            double end = start + cropFraction;
            int i0 = Math.Clamp((int)Math.Floor(start * n), 0, n - 1);
            int i1 = Math.Clamp((int)Math.Ceiling(end * n) - 1, i0, n - 1);

            double weighted = 0.0;
            for (int i = i0; i <= i1; i++)
            {
                double binStart = (double)i / n;
                double binEnd = (double)(i + 1) / n;
                double overlapStart = Math.Max(start, binStart);
                double overlapEnd = Math.Min(end, binEnd);
                double overlap = overlapEnd - overlapStart;
                if (overlap <= 0.0)
                    continue;

                double binFrac = overlap * n;
                double u = Math.Clamp((((overlapStart + overlapEnd) * 0.5) - start) / cropFraction, 0.0, 1.0);
                double kernelWeight = EvaluateCompositionKernel(u, isVertical);
                weighted += profile[i] * binFrac * kernelWeight;
            }

            double contentScore = weighted / total;

            // Penalize slicing through salient subject peaks at cropped edges (never at outer image bounds).
            // Comparing the bin strictly outside each crop boundary with the bin strictly inside ensures a
            // crop sitting cleanly at a subject boundary pays 0 cut, while slicing through a subject pays full cut.
            double cut = 0.0;
            if (start > 1e-4)
            {
                int leftIn = Math.Clamp((int)Math.Floor(start * n), 0, n - 1);
                int leftOut = Math.Max(0, leftIn - 1);
                cut += Math.Min(profile[leftOut], profile[leftIn]);
            }
            if (end < 1.0 - 1e-4)
            {
                int rightIn = Math.Clamp((int)Math.Ceiling(end * n) - 1, 0, n - 1);
                int rightOut = Math.Min(n - 1, rightIn + 1);
                cut += Math.Min(profile[rightIn], profile[rightOut]);
            }

            double cutPenalty = (cut / mean) * cutWeight;

            // Microscopic centre tie-breaker resolves flat plateaus without pulling off-centre subjects.
            double normDist = Math.Abs(start - centeredStart) / Math.Max(1e-6, centeredStart);
            double tieBreaker = 1e-4 * (1.0 - (normDist * normDist));

            return contentScore - cutPenalty + tieBreaker;
        }

        double centerScore = ScoreWindow(centeredStart);
        double bestScore = centerScore;
        double bestStart = centeredStart;

        for (int s = 0; s <= steps; s++)
        {
            double candidate = (maxStart * s) / steps;
            double score = ScoreWindow(candidate);
            if (score > bestScore)
            {
                bestScore = score;
                bestStart = candidate;
            }
        }

        // Local sub-step refinement around the winning coarse position (converges to sub-pixel accuracy
        // even on 9000 px panoramas without inflating the main grid).
        double stepSpan = maxStart / steps;
        double lo = Math.Max(0.0, bestStart - stepSpan);
        double hi = Math.Min(maxStart, bestStart + stepSpan);
        for (int iter = 0; iter < 8; iter++)
        {
            double m1 = lo + ((hi - lo) / 3.0);
            double m2 = hi - ((hi - lo) / 3.0);
            double s1 = ScoreWindow(m1);
            double s2 = ScoreWindow(m2);
            if (s1 > bestScore)
            {
                bestScore = s1;
                bestStart = m1;
            }
            if (s2 > bestScore)
            {
                bestScore = s2;
                bestStart = m2;
            }

            if (s1 >= s2)
                hi = m2;
            else
                lo = m1;
        }

        // Deadzone: if panning barely improves over exact centre, do not move the picture.
        double panThreshold = minGain + (centerBiasWeight * 0.5);
        if ((bestScore - centerScore) < panThreshold)
            return centeredStart;

        return Math.Clamp(bestStart, 0.0, maxStart);
    }

    private static double EvaluateCompositionKernel(double u, bool isVertical)
    {
        if (!isVertical)
        {
            // Smooth bell peaking at 0.5 so subjects sit comfortably away from screen bezels.
            return 0.80 + (0.20 * Math.Sin(Math.PI * u));
        }

        // Upper-third preference keeps heads, hair and hats clear of both top and bottom edges.
        double z = (u - 0.34) / 0.28;
        return 0.74 + (0.26 * Math.Exp(-0.5 * z * z));
    }

    /// <summary>
    /// Cross-validates BlazeFace detections against confidence, plausible box geometry and underlying
    /// visual saliency so background hallucinations cannot hijack the crop. Accepted faces apply a
    /// bounded boost that reinforces heads without erasing undetected secondary characters.
    /// </summary>
    private static void ApplyValidatedFaceBoost(
        double[] hProfile,
        double[] vProfile,
        IReadOnlyList<FaceBox>? faces,
        int imageWidth,
        int imageHeight,
        AutoFramingOptions options)
    {
        if (faces == null || faces.Count == 0)
            return;

        double hMean = Mean(hProfile);
        double vMean = Mean(vProfile);
        double hMax = Max(hProfile);
        double vMax = Max(vProfile);
        if (hMax <= 1e-6 || vMax <= 1e-6)
            return;

        double minConfidence = Math.Max(options.MinConfidence, options.FaceBoostMinConfidence);
        double saliencyFloor = Math.Max(0.0, options.FaceSaliencyFloorRatio);

        var candidates = new List<FaceBox>(faces.Count);
        FaceBox? primary = null;

        foreach (var face in faces)
        {
            if (face == null || !face.IsValid || face.Confidence < minConfidence)
                continue;

            // Reject extreme strip shapes that are almost always detector artifacts.
            double pixelW = face.Width * imageWidth;
            double pixelH = face.Height * imageHeight;
            double boxAspect = pixelH > 0 ? pixelW / pixelH : 0.0;
            if (boxAspect < 0.45 || boxAspect > 2.2)
                continue;

            // Saliency gate: face box must sit on genuine foreground/subject energy on both axes.
            double hSpanMean = MeanInSpan(hProfile, face.X, face.X + face.Width);
            double vSpanMean = MeanInSpan(vProfile, face.Y, face.Bottom);
            if (hSpanMean < hMean * saliencyFloor || vSpanMean < vMean * saliencyFloor)
                continue;

            candidates.Add(face);
            if (primary == null || face.Area > primary.Area)
                primary = face;
        }

        if (primary == null)
            return;

        double areaFloor = primary.Area * Math.Clamp(options.RelativeFaceAreaRatio, 0.0, 1.0);
        double hBoostCap = hMax * 0.45;
        double vBoostCap = vMax * 0.45;

        foreach (var face in candidates)
        {
            if (face.Area < areaFloor)
                continue;

            double weight = Math.Clamp(face.Confidence, 0.5, 1.0);

            // Expand horizontally for hair/ears/shoulders, vertically with headroom above forehead.
            double hLeft = Math.Clamp(face.X - (0.25 * face.Width), 0.0, 1.0);
            double hRight = Math.Clamp(face.X + face.Width + (0.25 * face.Width), 0.0, 1.0);
            AddSpanBoost(hProfile, hLeft, hRight, hBoostCap * weight);

            double vHeadTop = Math.Clamp(face.Y - (0.35 * face.Height), 0.0, 1.0);
            double vHeadBottom = Math.Clamp(face.Bottom + (0.60 * face.Height), 0.0, 1.0);
            AddSpanBoost(vProfile, vHeadTop, vHeadBottom, vBoostCap * weight);
        }
    }

    /// <summary>
    /// Exact analytical placement when no pixel attention profiles are supplied: centres off-centre
    /// subjects comfortably inside the frame (never bezel-pinning), preserves already-centred shots,
    /// and when two faces sit so far apart that centre misses both, frames the primary character.
    /// </summary>
    private static (double PlacedX, double PlacedY)? PlaceFacesAnalytically(
        IReadOnlyList<FaceBox>? faces,
        int imageWidth,
        int imageHeight,
        double targetW,
        double targetH,
        double scaledW,
        double scaledH,
        double centredX,
        double centredY,
        double coverageMinX,
        double coverageMinY,
        AutoFramingOptions options)
    {
        var band = SelectSubjects(faces, imageWidth, imageHeight, options);
        if (band == null)
            return null;

        // Find primary (largest confident) face in case a multi-face union is too wide to fit any face at centre.
        FaceBox? primary = null;
        if (faces != null)
        {
            foreach (var face in faces)
            {
                if (face == null || !face.IsValid || face.Confidence < options.MinConfidence)
                    continue;
                if (primary == null || face.Area > primary.Area)
                    primary = face;
            }
        }

        double placedX = PlaceFaceAxis(
            band.Left * scaledW,
            band.Right * scaledW,
            primary != null ? primary.X * scaledW : band.Left * scaledW,
            primary != null ? (primary.X + primary.Width) * scaledW : band.Right * scaledW,
            targetW,
            centredX,
            coverageMinX,
            options.EdgeMarginRatio);

        double placedY = PlaceFaceAxis(
            band.Top * scaledH,
            band.Bottom * scaledH,
            primary != null ? primary.Y * scaledH : band.Top * scaledH,
            primary != null ? primary.Bottom * scaledH : band.Bottom * scaledH,
            targetH,
            centredY,
            coverageMinY,
            options.TopMarginRatio);

        return (placedX, placedY);
    }

    private static double PlaceFaceAxis(
        double nearPx,
        double farPx,
        double primaryNearPx,
        double primaryFarPx,
        double target,
        double centred,
        double coverageMin,
        double marginRatio)
    {
        double margin = Math.Max(0.0, marginRatio) * target;

        // Already comfortably inside the safe zone: leave the artist's centred composition untouched.
        if (nearPx + centred >= margin && farPx + centred <= target - margin)
            return Math.Clamp(centred, coverageMin, 0.0);

        // If the union span exceeds the viewport and centring the union would push the primary face
        // off screen (e.g., two faces at opposite edges of a wide image), centre the primary face instead.
        double unionCentred = Math.Clamp((target - nearPx - farPx) / 2.0, coverageMin, 0.0);
        if (farPx - nearPx > target)
        {
            bool primaryVisible = primaryNearPx + unionCentred >= 0.0 && primaryFarPx + unionCentred <= target;
            if (!primaryVisible)
                return Math.Clamp((target - primaryNearPx - primaryFarPx) / 2.0, coverageMin, 0.0);
        }

        // Balance the subject comfortably near the viewport centre rather than pinning it against the bezel.
        return unionCentred;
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

    private static double[] ToSanitizedDoubleArray(float[] source)
    {
        var result = new double[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            float v = source[i];
            result[i] = float.IsFinite(v) && v > 0f ? v : 0.0;
        }

        return result;
    }

    private static double Mean(double[] values)
    {
        if (values.Length == 0)
            return 0.0;

        double sum = 0.0;
        for (int i = 0; i < values.Length; i++)
            sum += values[i];
        return sum / values.Length;
    }

    private static double Max(double[] values)
    {
        double max = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] > max)
                max = values[i];
        }

        return max;
    }

    private static double MeanInSpan(double[] profile, double normStart, double normEnd)
    {
        int n = profile.Length;
        if (n == 0)
            return 0.0;

        int i0 = Math.Clamp((int)Math.Floor(normStart * n), 0, n - 1);
        int i1 = Math.Clamp((int)Math.Ceiling(normEnd * n) - 1, i0, n - 1);

        double sum = 0.0;
        for (int i = i0; i <= i1; i++)
            sum += profile[i];
        return sum / (i1 - i0 + 1);
    }

    private static void AddSpanBoost(double[] profile, double normStart, double normEnd, double amplitude)
    {
        int n = profile.Length;
        if (n == 0 || amplitude <= 0.0 || normEnd <= normStart)
            return;

        int i0 = Math.Clamp((int)Math.Floor(normStart * n), 0, n - 1);
        int i1 = Math.Clamp((int)Math.Ceiling(normEnd * n) - 1, i0, n - 1);
        double center = (normStart + normEnd) * 0.5;
        double halfWidth = Math.Max(1e-4, (normEnd - normStart) * 0.5);

        for (int i = i0; i <= i1; i++)
        {
            double binStart = (double)i / n;
            double binEnd = (double)(i + 1) / n;
            double overlapStart = Math.Max(normStart, binStart);
            double overlapEnd = Math.Min(normEnd, binEnd);
            double overlap = overlapEnd - overlapStart;
            if (overlap <= 0.0)
                continue;

            double binFrac = overlap * n;
            double sampleCenter = (overlapStart + overlapEnd) * 0.5;
            double rel = Math.Clamp(Math.Abs(sampleCenter - center) / halfWidth, 0.0, 1.0);
            // Smooth raised profile (1.0 at centre, 0.6 at span edges) weighted by exact bin overlap.
            double weight = 0.60 + (0.40 * Math.Cos(rel * Math.PI * 0.5));
            profile[i] += amplitude * binFrac * weight;
        }
    }
}
