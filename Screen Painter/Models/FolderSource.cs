using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

public class FolderSource : CredentialedEntity, IEquatable<FolderSource>
{
    // Same as CloudAccount: the shared fields and their [JsonPropertyName] attributes already live
    // on CredentialedEntity, so the `new` copies are gone.
    [JsonPropertyName("pathOrUrl")]
    public string PathOrUrl { get; set; } = string.Empty;

    [JsonPropertyName("isActive")]
    public bool IsActive { get; set; } = true;

    public bool Equals(FolderSource? other) => other is not null && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is FolderSource source && Equals(source);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
}
