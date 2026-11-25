using System.Threading.Tasks;

namespace Screen_Painter.Services.Security;

/// <summary>
/// The platform secure-storage calls the key policy needs, behind an interface so the policy can
/// be tested against a storage double that fails on purpose.
/// </summary>
public interface ISecureStorageFacade
{
    Task<string?> GetAsync(string key);

    Task SetAsync(string key, string value);

    void Remove(string key);
}
