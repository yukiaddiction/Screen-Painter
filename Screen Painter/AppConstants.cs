namespace Screen_Painter;

/// <summary>
/// Static facade over the bound <see cref="AppSettings"/> plus fixed preference keys, so code that
/// cannot take DI still reads the same appsettings.json values.
/// </summary>
public static class AppConstants
{
    private static AppSettings? _settings;

    private static AppSettings Settings => _settings
        ?? throw new InvalidOperationException("AppConstants.Initialize must be called before app settings are read.");

    /// <summary>
    /// Must run once from <c>MauiProgram</c> before any service resolves. Earlier reads throw rather than
    /// fall back to compiled defaults; a second call throws because components captured the first.
    /// </summary>
    public static void Initialize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (Interlocked.CompareExchange(ref _settings, settings, null) != null)
            throw new InvalidOperationException("AppConstants has already been initialised for this process.");
    }

    public static int FallbackDisplayWidth => Settings.Wallpaper.FallbackDisplayWidth;
    public static int FallbackDisplayHeight => Settings.Wallpaper.FallbackDisplayHeight;
    public static int WallpaperPostApplyDelayMs => Settings.Wallpaper.PostApplyDelayMs;

    public static int ForegroundServicePollingIntervalSeconds => Settings.ForegroundService.PollingIntervalSeconds;

    public static int HttpRequestTimeoutSeconds => Settings.Http.RequestTimeoutSeconds;
    public static int HttpDownloadTimeoutSeconds => Settings.Http.DownloadTimeoutSeconds;
    public static int MaxHttpRedirects => Settings.Http.MaxRedirects;

    public static int MaxWebDavRecursionDepth => Settings.WebDav.MaxRecursionDepth;

    public static int DefaultCacheCountPerCollection => Settings.Cache.DefaultCountPerCollection;
    public static int CacheLowWatermarkCount => Settings.Cache.LowWatermarkCount;
    public static int CacheMinRetainedCount => Settings.Cache.MinRetainedCount;
    public static long MaxCacheSizeBytes => Settings.Cache.MaxSizeBytes;
    public static int CloudFolderIndexTtlMinutes => Settings.Cache.FolderIndexTtlMinutes;
    public static int CacheMaxConsecutiveDownloadFailures => Settings.Cache.MaxConsecutiveDownloadFailures;

    public static long DefaultAlarmIntervalMs => Settings.Alarm.IntervalMs;

    public static int WakeLockTimeoutMs => Settings.WakeLock.TimeoutMs;
    public static int RecentRotationThresholdSeconds => Settings.WakeLock.RecentRotationThresholdSeconds;

    public static int GalleryPageSize => Settings.Gallery.PageSize;
    public static int GalleryManifestTtlMinutes => Settings.Gallery.ManifestTtlMinutes;
    public static int GalleryThumbnailMaxPixels => Settings.Gallery.ThumbnailMaxPixels;
    public static int GalleryPreviewMaxPixels => Settings.Gallery.PreviewMaxPixels;
    public static int GalleryMaxParallelThumbnailJobs => Settings.Gallery.MaxParallelThumbnailJobs;
    public static int GalleryViewportLookahead => Settings.Gallery.ViewportLookahead;
    public static long GalleryMaxThumbCacheSizeBytes => Settings.Gallery.MaxThumbCacheSizeBytes;
    public static long GalleryMaxPreviewCacheSizeBytes => Settings.Gallery.MaxPreviewCacheSizeBytes;

    public static string DefaultAppTheme => Settings.App.DefaultTheme;
    public static int PromptMaxLength => Settings.App.PromptMaxLength;
    public const string AppThemePreferenceKey = "AppTheme";
    public const string DarkThemeValue = "Dark";
    public const string LightThemeValue = "Light";
    public const string AutoUpdateCheckPreferenceKey = "AutoUpdateCheck";

    public static bool AutoFramingEnabledByDefault => Settings.AutoFraming.EnabledByDefault;
    public static int AutoFramingCacheTtlDays => Settings.AutoFraming.CacheTtlDays;
    public static int AutoFramingMaxCacheEntries => Settings.AutoFraming.MaxCacheEntries;
    public const string AutoFramingPreferenceKey = "AutoFramingEnabled";

    public static bool DeduplicationEnabledByDefault => Settings.Deduplication.EnabledByDefault;
    public static int DeduplicationRotationWindow => Settings.Deduplication.RecentRotationWindow;
    public static int DeduplicationTimeWindowMinutes => Settings.Deduplication.RecentTimeWindowMinutes;
    public static int DeduplicationMaxDistinctImages => Settings.Deduplication.MaxDistinctImages;
    public static int DeduplicationMaxEntriesPerCollection => Settings.Deduplication.MaxEntriesPerCollection;
    public static int DeduplicationHistoryMaxAgeHours => Settings.Deduplication.HistoryMaxAgeHours;

#if ANDROID
    public const bool IsAutoFramingSupported = true;
#else
    public const bool IsAutoFramingSupported = false;
#endif

    /// <summary>Kept here so auto-framing is driven by one appsettings section, not constants spread across services.</summary>
    public static Services.Imaging.AutoFramingOptions CreateAutoFramingOptions() => new()
    {
        EdgeMarginRatio = Settings.AutoFraming.EdgeMarginRatio,
        SizeToleranceRatio = Settings.AutoFraming.SizeToleranceRatio,
        ShapeToleranceRatio = Settings.AutoFraming.ShapeToleranceRatio,
        RelativeFaceAreaRatio = Settings.AutoFraming.RelativeFaceAreaRatio,
        TorsoExtendRatio = Settings.AutoFraming.TorsoExtendRatio,
        TopMarginRatio = Settings.AutoFraming.TopMarginRatio,
        MinConfidence = Settings.AutoFraming.MinConfidence,
        MaxPixels = Settings.AutoFraming.DetectionMaxPixels,
        MinFaceSizeInModelPixels = Settings.AutoFraming.MinFaceSizeInModelPixels,
        DetectionTimeoutMs = Settings.AutoFraming.DetectionTimeoutMs,
        AttentionMaxPixels = Settings.AutoFraming.AttentionMaxPixels,
        AttentionProfileBins = Settings.AutoFraming.AttentionProfileBins,
        FaceBoostMinConfidence = Settings.AutoFraming.FaceBoostMinConfidence,
        FaceSaliencyFloorRatio = Settings.AutoFraming.FaceSaliencyFloorRatio,
        BoundaryCutPenaltyWeight = Settings.AutoFraming.BoundaryCutPenaltyWeight,
        CenterBiasWeight = Settings.AutoFraming.CenterBiasWeight,
        MinScoreGainToPan = Settings.AutoFraming.MinScoreGainToPan
    };
}
