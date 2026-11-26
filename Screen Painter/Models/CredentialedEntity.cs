using System;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

/// <summary>
/// Shared persisted fields; subclasses must not redeclare them with <c>new</c>. Id is init-only
/// because subclasses use it as their equality and hash key.
/// </summary>
public abstract class CredentialedEntity
{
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
