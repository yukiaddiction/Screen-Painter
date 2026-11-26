using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

public class FolderSource : CredentialedEntity, IEquatable<FolderSource>
{
    // Same as CloudAccount: the shared fields and their [JsonPropertyName] attributes already live
    // on CredentialedEntity, so the `new` copies are gone.

    /// <summary>
    /// For a local folder this is the persisted Storage Access Framework tree URI returned by the
    /// system folder picker. Collections saved before that migration still contain an absolute
    /// filesystem path here until the editor re-picks the folder.
    /// </summary>
    [JsonPropertyName("pathOrUrl")]
    public string PathOrUrl { get; set; } = string.Empty;

    [JsonPropertyName("isActive")]
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// View state only: set at load time when <see cref="PathOrUrl"/> is not a SAF tree URI
    /// (typically an absolute path from before the picker migration), so the editor can offer a
    /// one-time re-pick without treating the folder as gone.
    /// </summary>
    [JsonIgnore]
    public bool NeedsAccessRepick { get; set; }

    public bool Equals(FolderSource? other) => other is not null && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is FolderSource source && Equals(source);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
}
