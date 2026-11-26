using System;

namespace Screen_Painter;

/// <summary>
/// Builds route strings in one place so every call site uses the same query parameter names and escaping.
/// </summary>
public static class Routes
{
    private const string ImageEditorRoute = "ImageEditorPage";

    public static string ImageEditor(string collectionId)
        => $"{ImageEditorRoute}?collectionId={Uri.EscapeDataString(collectionId)}";

    /// <summary><paramref name="previewPath"/> is optional because a cloud picture may not be cached as a thumbnail yet.</summary>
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
