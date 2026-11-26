using System.Threading.Tasks;
using Screen_Painter.Models;
using Screen_Painter.Services.Security;

namespace Screen_Painter.Services.Storage;

public static class StorageProviderExtensions
{
    /// <summary>
    /// Decrypts the username/password pair every credentialed source stores. Both values are
    /// optional on disk, so a missing side becomes the empty string rather than failing the whole
    /// request.
    /// </summary>
    public static async Task<(string username, string password)> DecryptCredentialsAsync(
        this ISecureStorageService secureStorage,
        CredentialedEntity entity)
    {
        var username = await secureStorage.DecryptAndGetAsync(entity.EncryptedUsername) ?? string.Empty;
        var password = await secureStorage.DecryptAndGetAsync(entity.EncryptedPasswordOrToken) ?? string.Empty;
        return (username, password);
    }
}
