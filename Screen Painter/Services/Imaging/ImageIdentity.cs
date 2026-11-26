namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The one stable identity for a picture, whatever route it arrived by: a cloud picture keeps the
/// hash embedded in its cached file name, a local picture hashes its path, so the repeat history and
/// the detection cache agree on what "the same picture" means.
/// </summary>
public static class ImageIdentity
{
    /// <summary>
    /// Identity of a picture named by a local file path. Returns the embedded key when the file came
    /// out of the cloud cache, and a hash of the path otherwise.
    /// </summary>
    public static string FromFilePath(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return string.Empty;

        var stem = System.IO.Path.GetFileNameWithoutExtension(filePath);
        return ImageKey.IsKey(stem) ? stem.ToLowerInvariant() : ImageKey.Compute(filePath);
    }
}
