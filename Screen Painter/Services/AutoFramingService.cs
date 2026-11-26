using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Screen_Painter.Models;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Services;

public interface IAutoFramingService
{
    /// <summary>Returns <paramref name="config"/> unchanged whenever auto-framing is off, unavailable or finds no face.</summary>
    Task<ImageFramingConfig> ResolveAsync(
        WallpaperCollection collection,
        string? imagePath,
        string? detectionKey,
        ImageFramingConfig config);
}

/// <summary>
/// Adds face-aware placement for the real wallpaper surface on top of the incoming config (so manual
/// overrides still win). Every failure returns the config untouched, so this can never block an apply.
/// </summary>
public class AutoFramingService : IAutoFramingService
{
    private readonly IFaceDetector _detector;
    private readonly FaceDetectionCache _cache;
    private readonly IThumbnailService _thumbnailService;
    private readonly AutoFramingOptions _options;
    private readonly ILogger<AutoFramingService> _logger;

    public AutoFramingService(
        IFaceDetector detector,
        FaceDetectionCache cache,
        IThumbnailService thumbnailService,
        AutoFramingOptions options,
        ILogger<AutoFramingService> logger)
    {
        _detector = detector;
        _cache = cache;
        _thumbnailService = thumbnailService;
        _options = options;
        _logger = logger;
    }

    public async Task<ImageFramingConfig> ResolveAsync(
        WallpaperCollection collection,
        string? imagePath,
        string? detectionKey,
        ImageFramingConfig config)
    {
        config ??= new ImageFramingConfig();

        if (collection == null || !collection.AutoFramingEnabled)
            return config;

        if (string.IsNullOrEmpty(imagePath))
            return config;

        // Never key on the raw path: cloud files are deleted after apply and re-downloaded, so a
        // path-keyed detection would never hit again. ImageIdentity is the app-wide identity.
        var key = string.IsNullOrEmpty(detectionKey)
            ? ImageIdentity.FromFilePath(imagePath)
            : detectionKey;

        // Outside the try so a missing display isn't logged as a detection fault.
        var surface = WallpaperSurfaceSize.NormalizeToPortrait(
            DeviceDisplaySize.width, DeviceDisplaySize.height);

        if (surface.width <= 0 || surface.height <= 0)
            return config;

        // Header-only check that keeps the detector out of the common already-phone-shaped case.
        if (await ShouldKeepUnframedAsync(imagePath, surface).ConfigureAwait(false))
            return config;

        try
        {
            var detection = await _cache
                .GetOrDetectAsync(key, imagePath, _options, _detector)
                .ConfigureAwait(false);

            if (detection == null || (!detection.HasAttentionProfile && !detection.HasFaces))
            {
                _logger.LogDebug("Auto-framing: no usable subject signal in {File}, keeping manual framing",
                    System.IO.Path.GetFileName(imagePath));
                return config;
            }

            var computed = AutoFramingCalculator.Compute(
                detection.ImageWidth,
                detection.ImageHeight,
                surface.width,
                surface.height,
                config,
                detection,
                _options);

            if (computed == null)
                return config;

            _logger.LogInformation(
                "Auto-framing applied — collection: {Name}, image: {File}, surface: {W}x{H}, faces: {Count}, attention: {HasAttention}, scale: {Scale:F3}, offset: {Dx:F0},{Dy:F0}",
                collection.Name, System.IO.Path.GetFileName(imagePath),
                surface.width, surface.height, detection.Faces.Length,
                detection.HasAttentionProfile,
                computed.Scale, computed.OffsetX, computed.OffsetY);

            return computed;
        }
        catch (Exception ex)
        {
            // Belt and braces: the wallpaper must still be applied even if this layer misbehaves.
            _logger.LogWarning(ex, "Auto-framing failed for {File}, falling back to manual framing",
                System.IO.Path.GetFileName(imagePath));
            return config;
        }
    }

    /// <summary>
    /// True when the picture already suits the surface. Unknown dimensions return <c>false</c> so the
    /// picture is analysed; the header read runs on a worker because this precedes the first await of a UI apply.
    /// </summary>
    private async Task<bool> ShouldKeepUnframedAsync(string imagePath, (int width, int height) surface)
    {
        try
        {
            var source = await Task
                .Run(() => _thumbnailService.GetImageDimensions(imagePath))
                .ConfigureAwait(false);

            if (source == null)
                return false;

            if (AutoFramingGate.NeedsFraming(
                source.Value.Width, source.Value.Height,
                surface.width, surface.height,
                _options))
                return false;

            _logger.LogDebug(
                "Auto-framing skipped — source {W}x{H} already suits surface {SW}x{SH}",
                source.Value.Width, source.Value.Height, surface.width, surface.height);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Auto-framing source probe failed for {File}, analysing instead",
                System.IO.Path.GetFileName(imagePath));
            return false;
        }
    }

    private static (int width, int height) DeviceDisplaySize
    {
        get
        {
            int width = AppConstants.FallbackDisplayWidth;
            int height = AppConstants.FallbackDisplayHeight;

            try
            {
                var info = Microsoft.Maui.Devices.DeviceDisplay.Current.MainDisplayInfo;
                if (info.Width > 0 && info.Height > 0)
                {
                    width = (int)Math.Round(info.Width);
                    height = (int)Math.Round(info.Height);
                }
            }
            catch
            {
                // No display in receivers/services; the appsettings fallback keeps the math sane.
            }

            return (width, height);
        }
    }
}
