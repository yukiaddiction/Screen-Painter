namespace Screen_Painter;

public static class AppConstants
{
    private static AppSettings? _settings;

    /// <summary>
    /// The one settings instance this process was configured with. Reading before the composition
    /// root has bound it is a programming error, so it fails loudly instead of silently handing out
    /// compiled defaults that ignore appsettings.json.
    /// </summary>
    private static AppSettings Settings => _settings
        ?? throw new InvalidOperationException("AppConstants.Initialize must be called before app settings are read.");

    /// <summary>
    /// Binds the tunables exactly once per process. Re-initialising used to replace the instance
    /// every component had already captured without telling anyone; a second call is now treated
    /// as the composition bug it is. Call it from <c>MauiProgram</c> right after binding
    /// <see cref="AppSettings"/>, before any service or page is resolved.
    /// </summary>
    public static void Initialize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (Interlocked.CompareExchange(ref _settings, settings, null) != null)
            throw new InvalidOperationException("AppConstants has already been initialised for this process.");
    }

    // Wallpaper
    public static int FallbackDisplayWidth => Settings.Wallpaper.FallbackDisplayWidth;
    public static int FallbackDisplayHeight => Settings.Wallpaper.FallbackDisplayHeight;
    public static int WallpaperPostApplyDelayMs => Settings.Wallpaper.PostApplyDelayMs;

    // Foreground Service
    public static int ForegroundServicePollingIntervalSeconds => Settings.ForegroundService.PollingIntervalSeconds;

    // HTTP
    public static int HttpRequestTimeoutSeconds => Settings.Http.RequestTimeoutSeconds;
    public static int HttpDownloadTimeoutSeconds => Settings.Http.DownloadTimeoutSeconds;
    public static int MaxHttpRedirects => Settings.Http.MaxRedirects;

    // WebDAV
    public static int MaxWebDavRecursionDepth => Settings.WebDav.MaxRecursionDepth;

    // Cache
    public static int DefaultCacheCountPerCollection => Settings.Cache.DefaultCountPerCollection;
    public static long MaxCacheSizeBytes => Settings.Cache.MaxSizeBytes;

    // Alarm
    public static long DefaultAlarmIntervalMs => Settings.Alarm.IntervalMs;

    // Wake Lock
    public static int WakeLockTimeoutMs => Settings.WakeLock.TimeoutMs;
    public static int RecentRotationThresholdSeconds => Settings.WakeLock.RecentRotationThresholdSeconds;

    // Gallery
    public static int GalleryPageSize => Settings.Gallery.PageSize;
    public static int GalleryManifestTtlMinutes => Settings.Gallery.ManifestTtlMinutes;
    public static int GalleryThumbnailMaxPixels => Settings.Gallery.ThumbnailMaxPixels;
    public static int GalleryPreviewMaxPixels => Settings.Gallery.PreviewMaxPixels;
    public static int GalleryMaxParallelThumbnailJobs => Settings.Gallery.MaxParallelThumbnailJobs;
    public static int GalleryViewportLookahead => Settings.Gallery.ViewportLookahead;
    public static long GalleryMaxThumbCacheSizeBytes => Settings.Gallery.MaxThumbCacheSizeBytes;
    public static long GalleryMaxPreviewCacheSizeBytes => Settings.Gallery.MaxPreviewCacheSizeBytes;

    // App
    public static string DefaultAppTheme => Settings.App.DefaultTheme;
    public static int PromptMaxLength => Settings.App.PromptMaxLength;
    public const string AppThemePreferenceKey = "AppTheme";
    public const string DarkThemeValue = "Dark";
    public const string LightThemeValue = "Light";
    public const string AutoUpdateCheckPreferenceKey = "AutoUpdateCheck";

    // Smart Auto-Framing
    public static bool AutoFramingEnabledByDefault => Settings.AutoFraming.EnabledByDefault;
    public static int AutoFramingCacheTtlDays => Settings.AutoFraming.CacheTtlDays;
    public static int AutoFramingMaxCacheEntries => Settings.AutoFraming.MaxCacheEntries;
    public const string AutoFramingPreferenceKey = "AutoFramingEnabled";

    // Recent-Repeat Prevention
    public static bool DeduplicationEnabledByDefault => Settings.Deduplication.EnabledByDefault;
    public static int DeduplicationRotationWindow => Settings.Deduplication.RecentRotationWindow;
    public static int DeduplicationTimeWindowMinutes => Settings.Deduplication.RecentTimeWindowMinutes;
    public static int DeduplicationMaxDistinctImages => Settings.Deduplication.MaxDistinctImages;
    public static int DeduplicationMaxEntriesPerCollection => Settings.Deduplication.MaxEntriesPerCollection;
    public static int DeduplicationHistoryMaxAgeHours => Settings.Deduplication.HistoryMaxAgeHours;

    /// <summary>
    /// Face detection ships only in the Android build, because wallpaper management itself is
    /// Android-only. The UI uses this to avoid offering a switch that could not do anything.
    /// </summary>
#if ANDROID
    public const bool IsAutoFramingSupported = true;
#else
    public const bool IsAutoFramingSupported = false;
#endif

    /// <summary>
    /// Builds the tunables handed to the detector and the framing math. Kept here so the whole
    /// feature is driven by one appsettings section instead of constants spread across services.
    /// </summary>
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
