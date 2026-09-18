namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The one stable identity for a picture, whatever route it arrived by.
///
/// <para>
/// Cloud pictures are downloaded to the cache under <c>{sha256(remoteIdentifier)}{extension}</c>, so
/// the file-name stem is already that hash. Because the cached file is deleted after every apply
/// and re-downloaded under the same name later, the path alone cannot identify a picture across
/// rotations — the stem can. Local pictures keep their own path as their identity.
/// </para>
///
/// <para>
/// This lives on its own so the repeat history and the face-detection cache agree on what "the same
/// picture" means; two different derivations would silently never match.
/// </para>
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
