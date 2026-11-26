using System;

namespace Screen_Painter;

/// <summary>
/// The route strings the app navigates to. The framing editor was opened from three call sites
/// with the same query-string construction copied into each; building it in one place keeps the
/// parameter names and escaping identical.
/// </summary>
public static class Routes
{
    private const string ImageEditorRoute = "ImageEditorPage";

    /// <summary>Opens the framing editor for a collection with no specific picture selected.</summary>
    public static string ImageEditor(string collectionId)
        => $"{ImageEditorRoute}?collectionId={Uri.EscapeDataString(collectionId)}";

    /// <summary>
    /// Opens the framing editor for one picture inside a collection. <paramref name="previewPath"/>
    /// is optional because a cloud picture may not have a thumbnail cache entry yet.
    /// </summary>
    public static string ImageEditor(
        string collectionId,
        string imageKey,
        string identifier,
        string folderId,
        string? previewPath)
    {
        var route = $"{ImageEditorRoute}?collectionId={Uri.EscapeDataString(collectionId)}" +
                    $"&imageKey={Uri.EscapeDataString(imageKey)}" +
                    $"&identifier={Uri.EscapeDataString(identifier)}" +
                    $"&folderId={Uri.EscapeDataString(folderId)}";
        if (!string.IsNullOrEmpty(previewPath))
        {
            route += $"&previewPath={Uri.EscapeDataString(previewPath)}";
        }

        return route;
    }
}
