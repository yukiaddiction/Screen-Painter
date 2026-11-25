using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

public class CloudAccount : CredentialedEntity, IEquatable<CloudAccount>
{
    // The shared fields are deliberately not redeclared here with `new`: CredentialedEntity already
    // carries the [JsonPropertyName] attributes, so a redeclaration only duplicated the on-disk
    // contract and hid the base members for nothing.

    [JsonPropertyName("serverUrl")]
    public string ServerUrl { get; set; } = string.Empty;

    public bool Equals(CloudAccount? other) => other is not null && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is CloudAccount account && Equals(account);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
}
