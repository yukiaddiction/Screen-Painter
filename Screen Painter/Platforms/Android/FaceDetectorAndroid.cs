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
// The binding keeps the generated options type nested inside the detector class.
using MpFaceDetectorOptions = MediaPipe.Tasks.Vision.FaceDetector.FaceDetector.FaceDetectorOptions;
using MpRunningMode = MediaPipe.Tasks.Vision.Core.RunningMode;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// On-device face detection for auto-framing, backed by MediaPipe Tasks Vision and the bundled
/// BlazeFace short-range model. Fully offline: no network access, and no image ever leaves the
/// device.
///
/// <para>
/// The Android Context is resolved lazily rather than injected, because this service is also
/// constructed from receivers and the foreground service, where no Activity exists.
/// </para>
/// </summary>
[SupportedOSPlatform("android")]
public class FaceDetectorAndroid : IFaceDetector
{
    private readonly ILogger<FaceDetectorAndroid> _logger;
    private readonly object _initLock = new();

    /// <summary>
    /// Serialises the whole detect-and-configure path. MediaPipe's detector object is native and
    /// single-use: two rotations detecting at once, or a detector being closed while another
    /// thread is inside Detect, is a native crash that no managed catch can survive.
    /// </summary>
    private readonly SemaphoreSlim _detectGate = new(1, 1);

    /// <summary>When initialisation last failed, so the retry can be bounded rather than permanent.</summary>
    private DateTime _initFailedAtUtc = DateTime.MinValue;

    /// <summary>How long a failed initialisation is trusted before it is attempted again.</summary>
    private static readonly TimeSpan InitRetryCooldown = TimeSpan.FromMinutes(5);

    private MpFaceDetector? _detector;
    private bool _initFailed;
    private float _configuredConfidence = -1f;

    public FaceDetectorAndroid(ILogger<FaceDetectorAndroid> logger)
    {
        _logger = logger;
    }

    public async Task<FaceDetectionResult?> DetectAsync(
        string imagePath,
        AutoFramingOptions options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(imagePath))
            return null;

        // One detection at a time, including the create/close of the native detector it uses.
        await _detectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // MediaPipe inference is blocking native work; keep it off the caller's thread.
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
        // Application.Context: detection runs on a background thread owned by the rotation service,
        // and an activity reference there outlives the activity that created it.
        var context = global::Android.App.Application.Context;
        if (context == null)
            return null;

        // Two passes: read the real dimensions first, then decode a bounded bitmap.
        var (width, height) = ReadImageSize(context, imagePath);
        if (width <= 0 || height <= 0)
            return null;

        cancellationToken.ThrowIfCancellationRequested();

        // The decode budget is the AutoFraming "DetectionMaxPixels" setting. Clamped because the
        // value is file-editable: an absurd one would force a full-size decode on a 48MP photo and
        // take the process down with the OutOfMemoryError this bound exists to prevent.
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

    /// <summary>
    /// Highest score across the detection's categories. BlazeFace emits a single "face" category,
    /// but reading the list keeps this correct if the model is ever swapped.
    /// </summary>
    private static double ReadConfidence(MpDetection detection)
    {
        // Same reason as Detections(): `categories(int)` suppresses the `categories()` getter.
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
    /// Builds (and caches) the MediaPipe detector. Rebuilt only when the confidence floor changes,
    /// since that is the sole option this project varies at runtime.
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
                // A failure is not necessarily permanent: an update can add the asset back, or the
                // native library can fail once for a transient reason. Retry after a cooldown
                // instead of disabling auto-framing for the rest of the install.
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
                    // CPU only: this runs once per wallpaper on a downscaled bitmap, where CPU is
                    // already fast enough, and it avoids the GPU delegate's extra native surface.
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
                // Most likely the model asset is missing from the APK. Fail once and keep failing
                // quietly: auto-framing then degrades to the user's existing manual framing.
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
    /// Decodes the image no larger than <paramref name="maxLongEdge"/> on its long edge, halving with
    /// BitmapFactory's inSampleSize. Detection does not need full resolution, and this is what keeps
    /// inference memory-bounded on a very large photo.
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

            // Face boxes are normalized against the bitmap MediaPipe actually sees, so the rotation
            // has to happen before inference: a sideways face is much harder for BlazeFace to find.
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
