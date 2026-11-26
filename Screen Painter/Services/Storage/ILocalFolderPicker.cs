using System.Threading;
using System.Threading.Tasks;

namespace Screen_Painter.Services.Storage;

/// <summary>Result of <see cref="ILocalFolderPicker.PickFolderAsync"/>.</summary>
public sealed record LocalFolderPickResult(
    bool IsSuccessful,
    string? Uri,
    string? DisplayName,
    string? ErrorMessage = null)
{
    /// <summary>The user backed out of the picker; nothing was wrong and no message is needed.</summary>
    public static LocalFolderPickResult Canceled { get; } = new(false, null, null);

    public static LocalFolderPickResult Failed(string message) => new(false, null, null, message);
}

/// <summary>
/// Opens the platform folder chooser and returns the chosen folder as a persistable document-tree
/// URI. The platform implementation owns the Android intent and the persistable permission grant,
/// so a caller never has to deal with a filesystem path or a raw activity result.
/// </summary>
public interface ILocalFolderPicker
{
    Task<LocalFolderPickResult> PickFolderAsync(CancellationToken ct = default);
}
