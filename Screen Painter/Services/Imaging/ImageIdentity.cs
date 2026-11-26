using System;
using System.IO;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The one stable identity for a picture, whatever route it arrived by: a cloud picture keeps the
/// hash embedded in its cached file name, a local picture hashes its path (or its SAF content URI),
/// so the repeat history and the detection cache agree on what "the same picture" means.
/// </summary>
public static class ImageIdentity
{
    /// <summary>
    /// Directory names the app writes generated key file names into. A 64-hex stem is only a cloud
    /// key inside one of them; a user's own photo that happens to be named that way is just a photo.
    /// </summary>
    private static readonly string[] GeneratedKeyDirectories = { "collection_cache", "thumbs", "previews" };

    /// <summary>
    /// Identity of a picture named by a local file path. Returns the embedded key when the file sits
    /// in one of the app's cache directories, and a hash of the path otherwise. The rule itself lives
    /// in <see cref="ImageKey.ForPath"/>, which needs to be told which root to trust.
    /// </summary>
    public static string FromFilePath(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return string.Empty;

        // A SAF document URI is opened through the content resolver, not the file system, so it has
        // no cache-directory name to inspect: the URI itself is the stable identity.
        if (ImageKey.IsContentUri(filePath))
            return ImageKey.Compute(filePath);

        return ImageKey.ForPath(filePath, FindCacheRoot(filePath));
    }

    /// <summary>The nearest ancestor directory that is one of the app's cache directories, or null.</summary>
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
