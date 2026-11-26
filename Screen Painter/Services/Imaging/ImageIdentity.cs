using System;
using System.IO;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The one stable identity for a picture, whatever route it arrived by, so the repeat history and
/// the detection cache agree on what "the same picture" means.
/// </summary>
public static class ImageIdentity
{
    private static readonly string[] GeneratedKeyDirectories = { "collection_cache", "thumbs", "previews" };

    /// <summary>
    /// A cloud picture keeps the key embedded in its cached file name; anything else hashes its path.
    /// A 64-hex name only counts as a key inside one of the app's cache directories.
    /// </summary>
    public static string FromFilePath(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return string.Empty;

        // A SAF URI has no cache-directory name to inspect; the URI itself is the identity.
        if (ImageKey.IsContentUri(filePath))
            return ImageKey.Compute(filePath);

        return ImageKey.ForPath(filePath, FindCacheRoot(filePath));
    }

    private static string? FindCacheRoot(string filePath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            while (!string.IsNullOrEmpty(directory))
            {
                var name = Path.GetFileName(directory);
                foreach (var candidate in GeneratedKeyDirectories)
                {
                    if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
                        return directory;
                }

                directory = Path.GetDirectoryName(directory);
            }
        }
        catch
        {
            // A malformed path cannot be proven to be a cache file.
        }

        return null;
    }
}
