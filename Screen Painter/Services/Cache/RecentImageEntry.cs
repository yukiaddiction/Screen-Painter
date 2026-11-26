using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// Persisted record of an applied picture. <see cref="Key"/> is the stable identity, never a cached
/// path (those are deleted after each apply). Lists are newest-first, so list position doubles as
/// the "rotations since shown" count.
/// </summary>
public class RecentImageEntry
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("appliedAtUtc")]
    public DateTime AppliedAtUtc { get; set; }
}
