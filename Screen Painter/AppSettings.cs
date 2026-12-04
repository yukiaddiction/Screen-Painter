using Screen_Painter.Services.Imaging;

namespace Screen_Painter;

/// <summary>
/// Bound from appsettings.json. Property initialisers are the fallbacks when the file or a key is
/// missing, so they must stay in sync with appsettings.json.
/// </summary>
public class AppSettings
{
    public WallpaperSettings Wallpaper { get; set; } = new();
    public ForegroundServiceSettings ForegroundService { get; set; } = new();
    public HttpSettings Http { get; set; } = new();
    public WebDavSettings WebDav { get; set; } = new();
    public CacheSettings Cache { get; set; } = new();
    public AlarmSettings Alarm { get; set; } = new();
    public WakeLockSettings WakeLock { get; set; } = new();
    public GallerySettings Gallery { get; set; } = new();
    public AutoFramingSettings AutoFraming { get; set; } = new();
    public DeduplicationSettings Deduplication { get; set; } = new();
    public ApplicationSettings App { get; set; } = new();
}

public class WallpaperSettings
{
    public int FallbackDisplayWidth { get; set; } = 1080;
    public int FallbackDisplayHeight { get; set; } = 1920;
    public int PostApplyDelayMs { get; set; } = 1000;
}

/// <summary>
/// Loop cadences in seconds. OnVisible polling is only a backstop for the home-key and screen-event
/// receivers, so it can be looser than the timer cadence; with only event-driven triggers the loop idles.
/// </summary>
public class ForegroundServiceSettings
{
    public int PollingIntervalSeconds { get; set; } = 10;
    public int OnVisiblePollingIntervalSeconds { get; set; } = 2;
    public int IdlePollingIntervalSeconds { get; set; } = 30;
}

/// <summary>
/// Downloads get their own timeout: it covers the whole body transfer, and the request timeout
/// would cut off a slow but healthy mobile download of a full-size wallpaper.
/// </summary>
public class HttpSettings
{
    public int RequestTimeoutSeconds { get; set; } = 30;
    public int DownloadTimeoutSeconds { get; set; } = 180;

    public int MaxRedirects { get; set; } = 5;
    public int PooledConnectionLifetimeMinutes { get; set; } = 5;
}

public class WebDavSettings
{
    public int MaxRecursionDepth { get; set; } = 10;
}

public class CacheSettings
{
    public int DefaultCountPerCollection { get; set; } = 10;
    public int LowWatermarkCount { get; set; } = 3;
    public int MinRetainedCount { get; set; } = 5;
    public long MaxSizeBytes { get; set; } = 500 * 1024 * 1024;
    public int FolderIndexTtlMinutes { get; set; } = 360;
    public int MaxConsecutiveDownloadFailures { get; set; } = 2;
}

public class AlarmSettings
{
    public long IntervalMs { get; set; } = 15 * 60 * 1000;
}

public class WakeLockSettings
{
    public int TimeoutMs { get; set; } = 30000;
    public int RecentRotationThresholdSeconds { get; set; } = 300;
}

public class GallerySettings
{
    public int PageSize { get; set; } = 60;
    public int ManifestTtlMinutes { get; set; } = 15;
    public int ThumbnailMaxPixels { get; set; } = 256;
    public int PreviewMaxPixels { get; set; } = 1080;
    public int MaxParallelThumbnailJobs { get; set; } = 3;
    public int ViewportLookahead { get; set; } = 24;
    public long MaxThumbCacheSizeBytes { get; set; } = 100 * 1024 * 1024;
    public long MaxPreviewCacheSizeBytes { get; set; } = 50 * 1024 * 1024;
}

public class ApplicationSettings
{
    public string DefaultTheme { get; set; } = "Dark";
    public int PromptMaxLength { get; set; } = 500;
}

/// <summary>
/// Face-aware wallpaper framing; the tuning values feed <c>AutoFramingOptions</c>.
/// EnabledByDefault only seeds new collections, each of which can override it.
/// </summary>
public class AutoFramingSettings
{
    public bool EnabledByDefault { get; set; }
    public double EdgeMarginRatio { get; set; } = AutoFramingOptions.DefaultEdgeMarginRatio;
    public double SizeToleranceRatio { get; set; } = AutoFramingOptions.DefaultSizeToleranceRatio;
    public double ShapeToleranceRatio { get; set; } = AutoFramingOptions.DefaultShapeToleranceRatio;
    public double TorsoExtendRatio { get; set; } = AutoFramingOptions.DefaultTorsoExtendRatio;
    public double RelativeFaceAreaRatio { get; set; } = AutoFramingOptions.DefaultRelativeFaceAreaRatio;
    public double TopMarginRatio { get; set; } = AutoFramingOptions.DefaultTopMarginRatio;
    public double MinConfidence { get; set; } = AutoFramingOptions.DefaultMinConfidence;
    public int DetectionMaxPixels { get; set; } = AutoFramingOptions.DefaultMaxPixels;
    public int MinFaceSizeInModelPixels { get; set; } = AutoFramingOptions.DefaultMinFaceSizeInModelPixels;
    public int DetectionTimeoutMs { get; set; } = AutoFramingOptions.DefaultDetectionTimeoutMs;
    public int AttentionMaxPixels { get; set; } = AutoFramingOptions.DefaultAttentionMaxPixels;
    public int AttentionProfileBins { get; set; } = AutoFramingOptions.DefaultAttentionProfileBins;
    public double FaceBoostMinConfidence { get; set; } = AutoFramingOptions.DefaultFaceBoostMinConfidence;
    public double FaceSaliencyFloorRatio { get; set; } = AutoFramingOptions.DefaultFaceSaliencyFloorRatio;
    public double BoundaryCutPenaltyWeight { get; set; } = AutoFramingOptions.DefaultBoundaryCutPenaltyWeight;
    public double CenterBiasWeight { get; set; } = AutoFramingOptions.DefaultCenterBiasWeight;
    public double MinScoreGainToPan { get; set; } = AutoFramingOptions.DefaultMinScoreGainToPan;
    public int CacheTtlDays { get; set; } = 30;
    public int MaxCacheEntries { get; set; } = 2000;
}

/// <summary>
/// Recent-repeat prevention, shared by all collections (each only opts in or out). The rotation window
/// is clamped to one less than the pool size so a small folder can still rotate, and below
/// MaxDistinctImages the rule is advisory because a tiny pool cannot honour a strict no-repeat.
/// </summary>
public class DeduplicationSettings
{
    public bool EnabledByDefault { get; set; } = true;
    public int RecentRotationWindow { get; set; } = 5;
    public int RecentTimeWindowMinutes { get; set; } = 60;
    public int MaxDistinctImages { get; set; } = 10;
    public int MaxEntriesPerCollection { get; set; } = 50;
    public int HistoryMaxAgeHours { get; set; } = 24;
}
