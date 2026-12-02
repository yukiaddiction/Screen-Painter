namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Tunables for smart auto-framing; every value is overridable from the "AutoFraming" appsettings
/// section. The defaults live here once: <see cref="AppSettings"/> binds its AutoFraming section to
/// these constants, so a missing appsettings.json cannot drift from the values the pipeline runs
/// with.
/// </summary>
public class AutoFramingOptions
{
    /// <summary>
    /// Highest-quality long edge, in pixels, that an image is downscaled to before inference.
    /// The detector walks down from this in powers of two until the decoded bitmap fits, so a
    /// very large photo never forces a full-size decode.
    /// </summary>
    public const int PreferredDecodeLongEdge = 640;

    public const double DefaultEdgeMarginRatio = 0.05;
    public const double DefaultSizeToleranceRatio = 0.20;
    public const double DefaultShapeToleranceRatio = 0.03;
    public const double DefaultTorsoExtendRatio = 2.4;
    public const double DefaultTopMarginRatio = 0.03;
    public const double DefaultRelativeFaceAreaRatio = 0.40;
    public const double DefaultMinConfidence = 0.5;
    public const int DefaultMaxPixels = 640;
    public const int DefaultMinFaceSizeInModelPixels = 24;
    public const long DefaultMinFileSizeBytes = 1024;
    public const int DefaultDetectionTimeoutMs = 4000;
    public const int DefaultAttentionMaxPixels = 160;
    public const int DefaultAttentionProfileBins = VisualAttentionAnalyzer.DefaultProfileBins;
    public const double DefaultFaceBoostMinConfidence = 0.65;
    public const double DefaultFaceSaliencyFloorRatio = 0.55;
    public const double DefaultBoundaryCutPenaltyWeight = 0.035;
    public const double DefaultCenterBiasWeight = 0.018;
    public const double DefaultMinScoreGainToPan = 0.015;

    /// <summary>
    /// How close to a screen side edge the subject may sit before the picture is panned
    /// horizontally, as a fraction of target width. Inside this band the picture is not moved at
    /// all, which is what keeps a picture the photographer already framed well untouched.
    /// </summary>
    public double EdgeMarginRatio { get; set; } = DefaultEdgeMarginRatio;

    /// <summary>
    /// How close the source's pixel size must be to the wallpaper surface, in each dimension, to
    /// count as already being the phone's own size and be applied with no framing at all.
    /// </summary>
    public double SizeToleranceRatio { get; set; } = DefaultSizeToleranceRatio;

    /// <summary>
    /// How close the source's aspect ratio must be to the surface's for the plain fill crop to be a
    /// pure uniform downscale, which also needs no framing at all.
    /// </summary>
    public double ShapeToleranceRatio { get; set; } = DefaultShapeToleranceRatio;

    /// <summary>
    /// How far below the face the subject is assumed to continue — head, shoulders and any held
    /// prop or gesture — expressed as a multiple of face height. Extends the subject band, so a
    /// gesture is not cropped away.
    /// </summary>
    public double TorsoExtendRatio { get; set; } = DefaultTorsoExtendRatio;

    /// <summary>
    /// Guaranteed headroom above the detected face, as a fraction of target height. This is also
    /// the vertical trigger: the picture is moved up or down only once the head comes closer to the
    /// top of the screen than this.
    /// </summary>
    public double TopMarginRatio { get; set; } = DefaultTopMarginRatio;

    /// <summary>
    /// How large a face must be, relative to the largest one, to count as part of the subject group.
    /// Two characters standing together are both framed; a face far enough back to be background
    /// detail falls below this and is ignored.
    /// </summary>
    public double RelativeFaceAreaRatio { get; set; } = DefaultRelativeFaceAreaRatio;

    /// <summary>Detections below this confidence are discarded.</summary>
    public double MinConfidence { get; set; } = DefaultMinConfidence;

    /// <summary>Long edge, in pixels, that the image is downscaled to before inference.</summary>
    public int MaxPixels { get; set; } = DefaultMaxPixels;

    /// <summary>Minimum accepted face box in inference pixels; smaller boxes are treated as noise.</summary>
    public int MinFaceSizeInModelPixels { get; set; } = DefaultMinFaceSizeInModelPixels;

    /// <summary>Detection is attempted only for files at least this large, in bytes.</summary>
    public long MinFileSizeBytes { get; set; } = DefaultMinFileSizeBytes;

    /// <summary>Wall-clock ceiling for one detection; on expiry the pipeline falls back to manual framing.</summary>
    public int DetectionTimeoutMs { get; set; } = DefaultDetectionTimeoutMs;

    public int AttentionMaxPixels { get; set; } = DefaultAttentionMaxPixels;

    public int AttentionProfileBins { get; set; } = DefaultAttentionProfileBins;

    public double FaceBoostMinConfidence { get; set; } = DefaultFaceBoostMinConfidence;

    public double FaceSaliencyFloorRatio { get; set; } = DefaultFaceSaliencyFloorRatio;

    public double BoundaryCutPenaltyWeight { get; set; } = DefaultBoundaryCutPenaltyWeight;

    public double CenterBiasWeight { get; set; } = DefaultCenterBiasWeight;

    public double MinScoreGainToPan { get; set; } = DefaultMinScoreGainToPan;
}
