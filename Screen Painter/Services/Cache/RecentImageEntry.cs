using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// One picture that was actually applied, together with when it was applied.
///
/// <para>
/// <see cref="Key"/> is the picture's stable identity (<c>Screen_Painter.Services.Imaging.ImageIdentity</c>),
/// never a local file path: a cloud picture's cached copy is deleted after every successful apply, so
/// a path-keyed memory would forget the picture the moment it appeared on screen. The order of the
/// entries also matters — index 0 is the most recent apply — which is what makes "rotations since
/// shown" countable without storing a separate counter.
/// </para>
/// </summary>
public class RecentImageEntry
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("appliedAtUtc")]
    public DateTime AppliedAtUtc { get; set; }
}
