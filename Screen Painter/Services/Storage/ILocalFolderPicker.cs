using System.Threading;
using System.Threading.Tasks;

namespace Screen_Painter.Services.Storage;

/// <summary>A null <c>ErrorMessage</c> on failure means the user canceled, so no message should be shown.</summary>
public sealed record LocalFolderPickResult(
    bool IsSuccessful,
    string? Uri,
    string? DisplayName,
    string? ErrorMessage = null)
{
    public static LocalFolderPickResult Canceled { get; } = new(false, null, null);

    public static LocalFolderPickResult Failed(string message) => new(false, null, null, message);
}

/// <summary>
/// Returns a persistable document-tree URI; the platform implementation owns the Android intent and
/// permission grant so callers never handle filesystem paths or raw activity results.
/// </summary>
public interface ILocalFolderPicker
{
    Task<LocalFolderPickResult> PickFolderAsync(CancellationToken ct = default);
}
