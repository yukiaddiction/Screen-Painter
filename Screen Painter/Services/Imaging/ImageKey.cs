using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Screen_Painter.Services.Imaging;

public static class ImageKey
{
    public static string Compute(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
            return string.Empty;

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(identifier));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// The identity of a file path. A cloud picture's cached copy is named after the hash of its
    /// remote identifier, so a 64-hex file name may be that identifier and not a name at all. That is
    /// only trusted when <paramref name="trustedCacheRoot"/> proves the file lives inside the app's
    /// cache directory; any user file whose name happens to be 64 hex characters would otherwise be
    /// mistaken for a cache entry and collide with a cloud picture.
    /// </summary>
    public static string ForPath(string path, string? trustedCacheRoot = null)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        var stem = Path.GetFileNameWithoutExtension(path);
        if (IsKey(stem) && IsUnderDirectory(path, trustedCacheRoot))
            return stem.ToLowerInvariant();

        return Compute(path);
    }

    private static bool IsUnderDirectory(string path, string? root)
    {
        if (string.IsNullOrEmpty(root))
            return false;

        try
        {
            var rootPath = Path.GetFullPath(root);
            if (!rootPath.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                rootPath += Path.DirectorySeparatorChar;

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            return Path.GetFullPath(path).StartsWith(rootPath, comparison);
        }
        catch
        {
            // A path that cannot be normalised cannot be proven to be inside the cache.
            return false;
        }
    }

    public static bool IsKey(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
            return false;

        foreach (var c in value)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
                return false;
        }

        return true;
    }
}
