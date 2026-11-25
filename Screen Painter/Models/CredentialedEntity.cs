using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

public abstract class CredentialedEntity
{
    /// <summary>
    /// The identity is immutable after construction on purpose: both entity types use it as their
    /// hash key and as the key for set membership, so a setter would let a live object change its own
    /// hash bucket. Object initializers and the JSON deserializer still set it.
    /// </summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = Guid.NewGuid().ToString();

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public StorageType Type { get; set; }

    [JsonPropertyName("encryptedUsername")]
    public string EncryptedUsername { get; set; } = string.Empty;

    [JsonPropertyName("encryptedPasswordOrToken")]
    public string EncryptedPasswordOrToken { get; set; } = string.Empty;
}
