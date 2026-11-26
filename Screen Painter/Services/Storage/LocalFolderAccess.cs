using System;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Classifies the identifier a local folder stores. Folders added through the system folder picker
/// hold a Storage Access Framework tree URI; folders saved by older versions still hold an absolute
/// filesystem path and only keep working through the legacy listing path until the user re-picks
/// them. Keeping the classification in one place means the provider, the migration prompt and the
/// editor cannot disagree about what a local folder looks like.
/// </summary>
public static class LocalFolderAccess
{
    private const string ContentPrefix = "content://";

    /// <summary>True for the persisted tree URI an ACTION_OPEN_DOCUMENT_TREE pick returns.</summary>
    public static bool IsSafTreeUri(string? pathOrUrl)
        => !string.IsNullOrEmpty(pathOrUrl)
           && pathOrUrl.StartsWith(ContentPrefix, StringComparison.OrdinalIgnoreCase)
           && pathOrUrl.Contains("/tree/", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for any content resolver URI, tree or document.</summary>
    public static bool IsContentUri(string? pathOrUrl)
        => !string.IsNullOrEmpty(pathOrUrl)
           && pathOrUrl.StartsWith(ContentPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a local folder identifier is not a Storage Access Framework tree URI, so it was
    /// saved before the folder-picker migration (typically an absolute filesystem path, possibly a
    /// typed relative path). Such a folder can only be read through the legacy fallback and needs a
    /// one-time re-pick.
    /// </summary>
    public static bool NeedsFolderAccessRepick(string? pathOrUrl)
        => !string.IsNullOrEmpty(pathOrUrl) && !IsSafTreeUri(pathOrUrl);

    /// <summary>
    /// Comparable form of a folder identifier: no surrounding whitespace and no trailing separator,
    /// so the same picked folder is not added twice under two spellings.
    /// </summary>
    public static string NormalizeIdentifier(string? pathOrUrl)
        => string.IsNullOrWhiteSpace(pathOrUrl)
            ? string.Empty
            : pathOrUrl.Trim().TrimEnd('/');
}
