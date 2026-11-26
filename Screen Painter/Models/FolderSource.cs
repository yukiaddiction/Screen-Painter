using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

/// <summary>
/// For a local folder, PathOrUrl is a persisted SAF tree URI. Collections saved before the picker
/// migration may still hold an absolute path; NeedsAccessRepick flags those so the editor offers a re-pick.
/// </summary>
public class FolderSource : CredentialedEntity, IEquatable<FolderSource>
{
    [JsonPropertyName("pathOrUrl")]
    public string PathOrUrl { get; set; } = string.Empty;

    [JsonPropertyName("isActive")]
    public bool IsActive { get; set; } = true;

    [JsonIgnore]
    public bool NeedsAccessRepick { get; set; }

    public bool Equals(FolderSource? other) => other is not null && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is FolderSource source && Equals(source);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
}
