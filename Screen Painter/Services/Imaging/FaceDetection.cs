using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// A detected face as a normalized rectangle (0..1, origin top-left) on the image the detector ran on.
/// Free of platform types so the auto-framing math stays unit-testable off-device.
/// </summary>
public class FaceBox
{
    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    [JsonPropertyName("width")]
    public double Width { get; set; }

    [JsonPropertyName("height")]
    public double Height { get; set; }

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonIgnore]
    public double Area => Width * Height;

    [JsonIgnore]
    public double CenterX => X + (Width / 2.0);

    [JsonIgnore]
    public double Bottom => Y + Height;

    [JsonIgnore]
    public bool IsValid => Width > 0 && Height > 0;
}

/// <summary>
/// One detection pass. Carries the measured bitmap's size so normalized coordinates are never
/// reinterpreted against a differently sized decode.
/// </summary>
public class FaceDetectionResult
{
    [JsonPropertyName("faces")]
    public FaceBox[] Faces { get; set; } = Array.Empty<FaceBox>();

    [JsonPropertyName("imageWidth")]
    public int ImageWidth { get; set; }

    [JsonPropertyName("imageHeight")]
    public int ImageHeight { get; set; }

    [JsonPropertyName("horizontalProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? HorizontalProfile { get; set; }

    [JsonPropertyName("verticalProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? VerticalProfile { get; set; }

    [JsonIgnore]
    public bool HasFaces => Faces != null && Faces.Length > 0;

    [JsonIgnore]
    public bool HasAttentionProfile =>
        HorizontalProfile is { Length: > 0 } && VerticalProfile is { Length: > 0 };

    [JsonIgnore]
    public bool IsUsable => ImageWidth > 0 && ImageHeight > 0;
}
