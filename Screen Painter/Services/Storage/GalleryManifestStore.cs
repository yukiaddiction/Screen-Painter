using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;

namespace Screen_Painter.Services.Storage;

public interface IGalleryManifestStore
{
    Task<GalleryManifest?> LoadAsync(string collectionId);
    bool IsFresh(GalleryManifest manifest);
    Task SaveAsync(string collectionId, GalleryManifest manifest);
    void Delete(string collectionId);
}

public class GalleryManifestStore : IGalleryManifestStore
{
    /// <summary>
    /// A manifest is a cache: losing one costs a rescan, never user data. So an unreadable or
    /// corrupt file simply means "no manifest" (the next save replaces it) and a transient read
    /// failure does not latch saves shut. Compact on purpose — the gallery reads it, not a person.
    /// </summary>
    private static readonly JsonDocumentStoreOptions ManifestOptions = new()
    {
        QuarantineOnCorruptJson = false,
        BlockSaveAfterFailedLoad = false,
        Indented = false,
    };

    private readonly ILogger<GalleryManifestStore> _logger;

    // One store per manifest file, so two saves of the same collection share one write gate. Kept
    // for the lifetime of this object: dropping the cached store on Delete would let a save still in
    // flight race a newly created gate on the same file.
    private readonly ConcurrentDictionary<string, JsonDocumentStore<GalleryManifest>> _stores = new(StringComparer.Ordinal);

    public GalleryManifestStore(ILogger<GalleryManifestStore> logger)
    {
        _logger = logger;
    }

    private static string GetManifestPath(string collectionId)
    {
        var dir = Path.Combine(FileSystem.CacheDirectory, "gallery_manifests");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{collectionId}.json");
    }

    private JsonDocumentStore<GalleryManifest> GetStore(string collectionId)
        => _stores.GetOrAdd(collectionId, id => new JsonDocumentStore<GalleryManifest>(
            GetManifestPath(id), ManifestOptions, logger: _logger));

    public async Task<GalleryManifest?> LoadAsync(string collectionId)
    {
        try
        {
            return await GetStore(collectionId).LoadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load gallery manifest for {Id}", collectionId);
            return null;
        }
    }
    public bool IsFresh(GalleryManifest manifest)
    {
        var age = DateTime.UtcNow - manifest.SavedUtc;
        return age <= TimeSpan.FromMinutes(AppConstants.GalleryManifestTtlMinutes);
    }

    public async Task SaveAsync(string collectionId, GalleryManifest manifest)
    {
        try
        {
            await GetStore(collectionId).SaveAsync(manifest).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save gallery manifest for {Id}", collectionId);
        }
    }

    public void Delete(string collectionId)
    {
        try
        {
            var path = GetManifestPath(collectionId);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete gallery manifest for {Id}", collectionId);
        }
    }
}
