#if ANDROID
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Android.Graphics;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;
using Screen_Painter.Services.Imaging;
using MpBaseOptions = MediaPipe.Tasks.Core.BaseOptions;
using MpBitmapImageBuilder = MediaPipe.Framework.Image.BitmapImageBuilder;
using MpDelegate = MediaPipe.Tasks.Core.Delegates;
using MpDetection = MediaPipe.Tasks.Components.Containers.Detection;
using MpFaceDetector = MediaPipe.Tasks.Vision.FaceDetector.FaceDetector;
using MpFaceDetectorOptions = MediaPipe.Tasks.Vision.FaceDetector.FaceDetector.FaceDetectorOptions;
using MpRunningMode = MediaPipe.Tasks.Vision.Core.RunningMode;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Offline face detection for auto-framing (MediaPipe + bundled BlazeFace short-range model); no image
/// leaves the device. Uses the application Context because it also runs where no Activity exists.
/// </summary>
[SupportedOSPlatform("android")]
public class FaceDetectorAndroid : IFaceDetector
{
    private readonly ILogger<FaceDetectorAndroid> _logger;
    private readonly object _initLock = new();

    private readonly SemaphoreSlim _detectGate = new(1, 1);

    private DateTime _initFailedAtUtc = DateTime.MinValue;

    private static readonly TimeSpan InitRetryCooldown = TimeSpan.FromMinutes(5);

    private MpFaceDetector? _detector;
    private bool _initFailed;
    private float _configuredConfidence = -1f;

    public FaceDetectorAndroid(ILogger<FaceDetectorAndroid> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Serialised end to end, including detector create/close: concurrent use of the native detector,
    /// or closing it mid-Detect, is a native crash no managed catch survives.
    /// </summary>
    public async Task<FaceDetectionResult?> DetectAsync(
        string imagePath,
        AutoFramingOptions options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(imagePath))
            return null;

        await _detectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => DetectInternal(imagePath, options, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _detectGate.Release();
        }
    }

    private FaceDetectionResult? DetectInternal(
        string imagePath,
        AutoFramingOptions options,
        CancellationToken cancellationToken)
    {
        var context = global::Android.App.Application.Context;
        if (context == null)
            return null;

        var (width, height) = ReadImageSize(context, imagePath);
        if (width <= 0 || height <= 0)
            return null;

        cancellationToken.ThrowIfCancellationRequested();

        // Clamped because the setting is file-editable: an absurd value would force a full-size
        // decode of a 48MP photo and crash with the OutOfMemoryError this bound prevents.
        int maxLongEdge = Math.Clamp(
            options?.MaxPixels ?? AutoFramingOptions.PreferredDecodeLongEdge,
            256,
            2048);

        using var bitmap = DecodeBounded(context, imagePath, width, height, maxLongEdge);
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return null;

        cancellationToken.ThrowIfCancellationRequested();

        // Pure-C# multi-cue visual attention runs on the already-decoded bitmap (~160 px, <15 ms)
        // so stylized anime illustrations, multi-character scenes and non-face images are framed well
        // even when BlazeFace misses or hallucinates.
        var attention = ComputeAttentionProfiles(bitmap, options);

        cancellationToken.ThrowIfCancellationRequested();

        var faces = RunBlazeFaceBestEffort(context, bitmap, options, cancellationToken);

        return new FaceDetectionResult
        {
            // Boxes and profiles are normalised to the decoded bitmap, so its size must travel with them.
            Faces = faces,
            ImageWidth = bitmap.Width,
            ImageHeight = bitmap.Height,
            HorizontalProfile = attention?.HorizontalProfile,
            VerticalProfile = attention?.VerticalProfile
        };
    }

    private (float[] HorizontalProfile, float[] VerticalProfile)? ComputeAttentionProfiles(
        Bitmap bitmap,
        AutoFramingOptions? options)
    {
        Bitmap? scaled = null;
        try
        {
            int maxEdge = Math.Clamp(
                options?.AttentionMaxPixels ?? AutoFramingOptions.DefaultAttentionMaxPixels,
                64,
                320);
            int bins = Math.Clamp(
                options?.AttentionProfileBins ?? AutoFramingOptions.DefaultAttentionProfileBins,
                16,
                128);

            Bitmap target = bitmap;
            int longEdge = Math.Max(bitmap.Width, bitmap.Height);
            if (longEdge > maxEdge)
            {
                double ratio = (double)maxEdge / longEdge;
                int sw = Math.Max(4, (int)Math.Round(bitmap.Width * ratio));
                int sh = Math.Max(4, (int)Math.Round(bitmap.Height * ratio));
                scaled = Bitmap.CreateScaledBitmap(bitmap, sw, sh, true);
                if (scaled != null)
                    target = scaled;
            }

            int w = target.Width;
            int h = target.Height;
            var pixels = new int[w * h];
            target.GetPixels(pixels, 0, w, 0, 0, w, h);

            return VisualAttentionAnalyzer.AnalyzeArgb(pixels, w, h, bins);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Visual attention extraction failed; falling back to face detections alone");
            return null;
        }
        finally
        {
            if (scaled != null)
            {
                scaled.Recycle();
                scaled.Dispose();
            }
        }
    }

    private FaceBox[] RunBlazeFaceBestEffort(
        global::Android.Content.Context context,
        Bitmap bitmap,
        AutoFramingOptions? options,
        CancellationToken cancellationToken)
    {
        try
        {
            var detector = GetDetector(context, options ?? new AutoFramingOptions());
            if (detector == null)
                return Array.Empty<FaceBox>();

            cancellationToken.ThrowIfCancellationRequested();

            using var mpImage = new MpBitmapImageBuilder(bitmap).Build();
            if (mpImage == null)
                return Array.Empty<FaceBox>();

            using var result = detector.Detect(mpImage);
            var detections = result?.Detections();
            if (detections == null || detections.Count == 0)
                return Array.Empty<FaceBox>();

            int longEdge = Math.Max(bitmap.Width, bitmap.Height);
            int minModelPx = Math.Max(1, options?.MinFaceSizeInModelPixels ?? AutoFramingOptions.DefaultMinFaceSizeInModelPixels);
            // Scale the minimum pixel floor with the actual decoded size so small full-body faces aren't dropped.
            double minDecodedPx = minModelPx * Math.Min(1.0, (double)longEdge / AutoFramingOptions.PreferredDecodeLongEdge);

            var faces = new List<FaceBox>(detections.Count);
            foreach (var detection in detections)
            {
                var box = detection?.BoundingBox();
                if (box == null)
                    continue;

                double bw = box.Width();
                double bh = box.Height();
                if (bw <= 0 || bh <= 0)
                    continue;

                if (bw < minDecodedPx && bh < minDecodedPx)
                    continue;

                double left = Clamp01(box.Left / bitmap.Width);
                double top = Clamp01(box.Top / bitmap.Height);
                double right = Clamp01(box.Right / bitmap.Width);
                double bottom = Clamp01(box.Bottom / bitmap.Height);
                double normW = right - left;
                double normH = bottom - top;
                if (normW <= 0 || normH <= 0)
                    continue;

                faces.Add(new FaceBox
                {
                    X = left,
                    Y = top,
                    Width = normW,
                    Height = normH,
                    Confidence = ReadConfidence(detection!)
                });
            }

            return faces.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "BlazeFace pass failed; continuing with visual attention profiles");
            return Array.Empty<FaceBox>();
        }
    }

    /// <summary>Takes the best category score: BlazeFace has one category, but this stays correct if the model changes.</summary>
    private static double ReadConfidence(MpDetection detection)
    {
        var categories = detection.Categories();
        if (categories == null || categories.Count == 0)
            return 1.0;

        double best = 0.0;
        foreach (var category in categories)
        {
            var score = category?.Score() ?? 0f;
            if (score > best)
                best = score;
        }

        return best;
    }

    private static double Clamp01(double value)
    {
        if (value < 0) return 0;
        if (value > 1) return 1;
        return value;
    }

    /// <summary>
    /// Cached detector, rebuilt only when the confidence floor (the only runtime-varied option) changes.
    /// A failed init is retried after <see cref="InitRetryCooldown"/> rather than disabling auto-framing for good.
    /// </summary>
    private MpFaceDetector? GetDetector(global::Android.Content.Context context, AutoFramingOptions options)
    {
        float confidence = (float)Math.Clamp(options?.MinConfidence ?? 0.5, 0.0, 1.0);

        lock (_initLock)
        {
            if (_detector != null && Math.Abs(_configuredConfidence - confidence) < float.Epsilon)
                return _detector;

            if (_initFailed && _detector == null)
            {
                if (DateTime.UtcNow - _initFailedAtUtc < InitRetryCooldown)
                    return null;

                _initFailed = false;
            }

            try
            {
                _detector?.Close();
                _detector = null;

                var baseOptions = MpBaseOptions.InvokeBuilder()
                    .SetModelAssetPath(FaceDetectorModel.AssetName)
                    // CPU is fast enough for one downscaled image per wallpaper and avoids the GPU
                    // delegate's extra native surface.
                    .SetDelegate(MpDelegate.Cpu)
                    .Build();

                var detectorOptions = MpFaceDetectorOptions.InvokeBuilder()
                    .SetBaseOptions(baseOptions)
                    .SetRunningMode(MpRunningMode.Image)
                    .SetMinDetectionConfidence(confidence)
                    .Build();

                _detector = MpFaceDetector.CreateFromOptions(context, detectorOptions);
                _configuredConfidence = confidence;
                return _detector;
            }
            catch (Exception ex)
            {
                // Usually a missing model asset; auto-framing degrades to manual framing.
                _logger.LogWarning(ex, "Face detector initialisation failed — auto-framing falls back to manual framing");
                _initFailed = true;
                _initFailedAtUtc = DateTime.UtcNow;
                _detector = null;
                return null;
            }
        }
    }

    private (int width, int height) ReadImageSize(global::Android.Content.Context context, string imagePath)
    {
        try
        {
            var (width, height, _, opened) = AndroidBitmapLoader.ReadOrientedSize(context, imagePath,
                ex => _logger.LogDebug(ex, "Could not open the image stream for face detection"));
            return opened ? (width, height) : (0, 0);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the image size for face detection");
            return (0, 0);
        }
    }

    /// <summary>
    /// Decodes at power-of-two inSampleSize so the long edge fits <paramref name="maxLongEdge"/>, keeping
    /// inference memory bounded on huge photos; detection doesn't need full resolution.
    /// </summary>
    private Bitmap? DecodeBounded(
        global::Android.Content.Context context,
        string imagePath,
        int width,
        int height,
        int maxLongEdge)
    {
        try
        {
            int sampleSize = 1;
            int longEdge = Math.Max(width, height);
            while (longEdge / sampleSize > maxLongEdge)
            {
                sampleSize *= 2;
            }

            // EXIF rotation must happen before inference: BlazeFace struggles with sideways faces.
            return AndroidBitmapLoader.DecodeSampled(context, imagePath, sampleSize,
                onOpenError: ex => _logger.LogDebug(ex, "Could not open the image stream for face detection"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not decode the image for face detection");
            return null;
        }
    }
}
#endif
