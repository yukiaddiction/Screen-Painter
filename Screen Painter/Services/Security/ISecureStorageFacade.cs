using System.Threading.Tasks;

namespace Screen_Painter.Services.Security;

/// <summary>Seam over platform secure storage so the key policy can be tested with a deliberately failing double.</summary>
public interface ISecureStorageFacade
{
    Task<string?> GetAsync(string key);

    Task SetAsync(string key, string value);

    void Remove(string key);
}
