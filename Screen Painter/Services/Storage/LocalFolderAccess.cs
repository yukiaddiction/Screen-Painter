using System;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Single source of truth for local folder identifiers: picker folders hold a SAF tree URI, while older
/// saves hold a filesystem path that only the legacy listing reads until the user re-picks.
/// </summary>
public static class LocalFolderAccess
{
    private const string ContentPrefix = "content://";

    /// <summary>Matches the persisted tree URI an ACTION_OPEN_DOCUMENT_TREE pick returns.</summary>
    public static bool IsSafTreeUri(string? pathOrUrl)
        => !string.IsNullOrEmpty(pathOrUrl)
           && pathOrUrl.StartsWith(ContentPrefix, StringComparison.OrdinalIgnoreCase)
           && pathOrUrl.Contains("/tree/", StringComparison.OrdinalIgnoreCase);

    public static bool IsContentUri(string? pathOrUrl)
        => !string.IsNullOrEmpty(pathOrUrl)
           && pathOrUrl.StartsWith(ContentPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Anything that isn't a SAF tree URI predates the folder-picker migration and needs a one-time re-pick.</summary>
    public static bool NeedsFolderAccessRepick(string? pathOrUrl)
        => !string.IsNullOrEmpty(pathOrUrl) && !IsSafTreeUri(pathOrUrl);

    /// <summary>Prevents the same folder being added twice under two spellings.</summary>
    public static string NormalizeIdentifier(string? pathOrUrl)
        => string.IsNullOrWhiteSpace(pathOrUrl)
            ? string.Empty
            : pathOrUrl.Trim().TrimEnd('/');
}
