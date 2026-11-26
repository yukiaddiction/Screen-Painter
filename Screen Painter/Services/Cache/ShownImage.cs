using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Services.Cache;

/// <summary>A shown picture as the repeat rule sees it; <see cref="Key"/> is a stable identity, not a file path.</summary>
public class ShownImage
{
    public ShownImage(string key, DateTime appliedAtUtc)
    {
        Key = key;
        AppliedAtUtc = appliedAtUtc;
    }

    [JsonPropertyName("key")]
    public string Key { get; }

    [JsonPropertyName("appliedAtUtc")]
    public DateTime AppliedAtUtc { get; }
}
