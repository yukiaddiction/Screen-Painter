using Screen_Painter.Services.Imaging;

namespace Screen_Painter;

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

public class ForegroundServiceSettings
{
    /// <summary>
    /// Cadence of the timer-trigger evaluation, in seconds. One loop iteration evaluates each
    /// trigger once, so this is how often a due timer collection is looked at.
    /// </summary>
    public int PollingIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Cadence of the OnVisible check, in seconds. It is a backstop only — the home-key and
    /// screen-event receivers fire immediately — so it can be looser than the timer cadence.
    /// </summary>
    public int OnVisiblePollingIntervalSeconds { get; set; } = 15;

    /// <summary>
    /// Cadence when only an event-driven trigger (ScreenAwake) is enabled, in seconds. Nothing in
    /// that case needs a frequent check, so the loop can idle instead of polling every few seconds.
    /// </summary>
    public int IdlePollingIntervalSeconds { get; set; } = 30;
}

public class HttpSettings
{
    public int RequestTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Wallpaper downloads are far larger than a PROPFIND, so they get their own budget. Thirty
    /// seconds covers the whole body transfer and truncates a slow but healthy mobile download.
    /// </summary>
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
    public long MaxSizeBytes { get; set; } = 500 * 1024 * 1024;
}

public class AlarmSettings
{
    public long IntervalMs { get; set; } = 15 * 60 * 1000;
}

public class WakeLockSettings
{
    // Must match appsettings.json: these are the values that apply when the file is missing, and
    // they used to disagree with it (10s/60s here against 30s/300s there).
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
/// Smart auto-framing: face-aware wallpaper placement computed for the device's real screen.
/// The numeric values feed <c>Screen_Painter.Services.Imaging.AutoFramingOptions</c>.
/// </summary>
public class AutoFramingSettings
{
    /// <summary>Default state for newly created collections; each collection can override it.</summary>
    public bool EnabledByDefault { get; set; }

    /// <summary>How close to a screen side edge the subject may sit before the picture is panned.</summary>
    public double EdgeMarginRatio { get; set; } = AutoFramingOptions.DefaultEdgeMarginRatio;

    /// <summary>How close the source's pixel size must be to the screen to need no framing at all.</summary>
    public double SizeToleranceRatio { get; set; } = AutoFramingOptions.DefaultSizeToleranceRatio;

    /// <summary>How close the source's aspect ratio must be to the screen's to need no framing at all.</summary>
    public double ShapeToleranceRatio { get; set; } = AutoFramingOptions.DefaultShapeToleranceRatio;

    /// <summary>How far below the face the subject continues, as a multiple of face height.</summary>
    public double TorsoExtendRatio { get; set; } = AutoFramingOptions.DefaultTorsoExtendRatio;

    /// <summary>How large a face must be, relative to the largest one, to join the subject group.</summary>
    public double RelativeFaceAreaRatio { get; set; } = AutoFramingOptions.DefaultRelativeFaceAreaRatio;

    /// <summary>Guaranteed headroom above the face, as a fraction of screen height.</summary>
    public double TopMarginRatio { get; set; } = AutoFramingOptions.DefaultTopMarginRatio;

    /// <summary>Detection confidence floor.</summary>
    public double MinConfidence { get; set; } = AutoFramingOptions.DefaultMinConfidence;

    /// <summary>Long edge, in pixels, that an image is downscaled to before inference.</summary>
    public int DetectionMaxPixels { get; set; } = AutoFramingOptions.DefaultMaxPixels;

    /// <summary>Minimum accepted face box in inference pixels.</summary>
    public int MinFaceSizeInModelPixels { get; set; } = AutoFramingOptions.DefaultMinFaceSizeInModelPixels;

    /// <summary>Wall-clock ceiling for a single detection, in milliseconds.</summary>
    public int DetectionTimeoutMs { get; set; } = AutoFramingOptions.DefaultDetectionTimeoutMs;

    /// <summary>Long edge, in pixels, used for pure-C# visual attention analysis.</summary>
    public int AttentionMaxPixels { get; set; } = AutoFramingOptions.DefaultAttentionMaxPixels;

    /// <summary>Number of normalized bins stored in each cached 1D visual attention profile.</summary>
    public int AttentionProfileBins { get; set; } = AutoFramingOptions.DefaultAttentionProfileBins;

    /// <summary>Minimum face confidence required before BlazeFace can boost the attention profile.</summary>
    public double FaceBoostMinConfidence { get; set; } = AutoFramingOptions.DefaultFaceBoostMinConfidence;

    /// <summary>Minimum foreground saliency support (relative to mean) required to accept a face box.</summary>
    public double FaceSaliencyFloorRatio { get; set; } = AutoFramingOptions.DefaultFaceSaliencyFloorRatio;

    /// <summary>Penalty weight against placing a crop boundary across a high-attention subject peak.</summary>
    public double BoundaryCutPenaltyWeight { get; set; } = AutoFramingOptions.DefaultBoundaryCutPenaltyWeight;

    /// <summary>Center inertia weight folded into the stability deadzone.</summary>
    public double CenterBiasWeight { get; set; } = AutoFramingOptions.DefaultCenterBiasWeight;

    /// <summary>Minimum score improvement over centred framing required before panning.</summary>
    public double MinScoreGainToPan { get; set; } = AutoFramingOptions.DefaultMinScoreGainToPan;

    /// <summary>How long a cached detection stays valid, in days.</summary>
    public int CacheTtlDays { get; set; } = 30;

    /// <summary>Maximum number of cached detections kept on disk.</summary>
    public int MaxCacheEntries { get; set; } = 2000;
}

/// <summary>
/// Preventing a picture from coming back too soon. The numbers are shared by every collection;
/// each collection decides only whether the protection applies to it.
/// </summary>
public class DeduplicationSettings
{
    /// <summary>Default state for newly created collections; each collection can override it.</summary>
    public bool EnabledByDefault { get; set; } = true;

    /// <summary>
    /// How many rotations a picture stays out of the pool. Clamped per collection to one less than
    /// the number of pictures available, so a small folder cannot be locked out of rotating.
    /// </summary>
    public int RecentRotationWindow { get; set; } = 5;

    /// <summary>How long a picture stays out of the pool, in minutes.</summary>
    public int RecentTimeWindowMinutes { get; set; } = 60;

    /// <summary>
    /// Below this many distinct pictures the rule is advisory only — a pool smaller than the
    /// rotation window cannot honour a strict no-repeat.
    /// </summary>
    public int MaxDistinctImages { get; set; } = 10;

    /// <summary>Rotations remembered per collection.</summary>
    public int MaxEntriesPerCollection { get; set; } = 50;

    /// <summary>How long a remembered rotation stays relevant, in hours.</summary>
    public int HistoryMaxAgeHours { get; set; } = 24;
}
