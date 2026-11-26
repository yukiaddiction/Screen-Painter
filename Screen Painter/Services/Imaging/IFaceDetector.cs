using System.Threading;
using System.Threading.Tasks;

namespace Screen_Painter.Services.Imaging;

/// <summary>Platform face detector; shared auto-framing logic only ever sees <see cref="FaceBox"/> values.</summary>
public interface IFaceDetector
{
    /// <summary>
    /// Returns the faces found, or <c>null</c> when the file cannot be analysed. Must never throw:
    /// auto-framing is best-effort and a failure falls back to the user's existing framing.
    /// </summary>
    Task<FaceDetectionResult?> DetectAsync(
        string imagePath,
        AutoFramingOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Identity of the detection model and preprocessing. Part of every cache key, so bump
/// <c>Version</c> whenever the bundled model or preprocessing changes to invalidate old detections.
/// </summary>
public static class FaceDetectorModel
{
    public const string AssetName = "blaze_face_short_range.tflite";
    public const string Version = "hybrid-attention-v2";
}
