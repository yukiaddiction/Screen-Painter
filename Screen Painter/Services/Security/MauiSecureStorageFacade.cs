using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Screen_Painter.Services.Security;

/// <summary>The platform implementation of <see cref="ISecureStorageFacade"/>.</summary>
public sealed class MauiSecureStorageFacade : ISecureStorageFacade
{
    public static MauiSecureStorageFacade Instance { get; } = new();

    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync(key);

    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);

    public void Remove(string key) => SecureStorage.Default.Remove(key);
}
