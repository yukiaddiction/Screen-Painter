using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// One picture that was shown, as the repeat rule sees it: its stable identity and when it last
/// appeared. Index 0 of a history list is the most recent apply.
/// </summary>
public class ShownImage
{
    public ShownImage(string key, DateTime appliedAtUtc)
    {
        Key = key;
        AppliedAtUtc = appliedAtUtc;
    }

    /// <summary>Stable picture identity, not a local file path.</summary>
    [JsonPropertyName("key")]
    public string Key { get; }

    [JsonPropertyName("appliedAtUtc")]
    public DateTime AppliedAtUtc { get; }
}
