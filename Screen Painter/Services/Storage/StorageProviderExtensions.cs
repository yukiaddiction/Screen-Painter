using System.Threading.Tasks;
using Screen_Painter.Models;
using Screen_Painter.Services.Security;

namespace Screen_Painter.Services.Storage;

public static class StorageProviderExtensions
{
    /// <summary>Both values are optional on disk, so a missing one becomes empty rather than failing the request.</summary>
    public static async Task<(string username, string password)> DecryptCredentialsAsync(
        this ISecureStorageService secureStorage,
        CredentialedEntity entity)
    {
        var username = await secureStorage.DecryptAndGetAsync(entity.EncryptedUsername) ?? string.Empty;
        var password = await secureStorage.DecryptAndGetAsync(entity.EncryptedPasswordOrToken) ?? string.Empty;
        return (username, password);
    }
}
