namespace Screen_Painter.Services.Imaging;

/// <summary>
/// Tunables for smart auto-framing, overridable from the "AutoFraming" appsettings section. The
/// defaults live here once and <see cref="AppSettings"/> binds to them, so a missing appsettings.json
/// cannot drift from what the pipeline runs with.
/// </summary>
public class AutoFramingOptions
{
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

    public double EdgeMarginRatio { get; set; } = DefaultEdgeMarginRatio;

    public double SizeToleranceRatio { get; set; } = DefaultSizeToleranceRatio;

    public double ShapeToleranceRatio { get; set; } = DefaultShapeToleranceRatio;

    public double TorsoExtendRatio { get; set; } = DefaultTorsoExtendRatio;

    public double TopMarginRatio { get; set; } = DefaultTopMarginRatio;

    public double RelativeFaceAreaRatio { get; set; } = DefaultRelativeFaceAreaRatio;

    public double MinConfidence { get; set; } = DefaultMinConfidence;

    public int MaxPixels { get; set; } = DefaultMaxPixels;

    public int MinFaceSizeInModelPixels { get; set; } = DefaultMinFaceSizeInModelPixels;

    public long MinFileSizeBytes { get; set; } = DefaultMinFileSizeBytes;

    public int DetectionTimeoutMs { get; set; } = DefaultDetectionTimeoutMs;

    public int AttentionMaxPixels { get; set; } = DefaultAttentionMaxPixels;

    public int AttentionProfileBins { get; set; } = DefaultAttentionProfileBins;

    public double FaceBoostMinConfidence { get; set; } = DefaultFaceBoostMinConfidence;

    public double FaceSaliencyFloorRatio { get; set; } = DefaultFaceSaliencyFloorRatio;

    public double BoundaryCutPenaltyWeight { get; set; } = DefaultBoundaryCutPenaltyWeight;

    public double CenterBiasWeight { get; set; } = DefaultCenterBiasWeight;

    public double MinScoreGainToPan { get; set; } = DefaultMinScoreGainToPan;
}
