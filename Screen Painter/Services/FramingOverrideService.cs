using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using Screen_Painter.Models;

namespace Screen_Painter.Services;

public interface IFramingOverrideService
{
    Task<ImageFramingConfig?> GetOverrideAsync(string collectionId, string imageKey);
    Task SetOverrideAsync(string collectionId, string imageKey, ImageFramingConfig config);
    Task RemoveOverrideAsync(string collectionId, string imageKey);
    Task RemoveAllForCollectionAsync(string collectionId);
    Task PruneAsync(string collectionId, ISet<string> validKeys);
    Task<HashSet<string>> GetOverrideKeysAsync(string collectionId);
    Task<ImageFramingConfig> ResolveFramingAsync(WallpaperCollection collection, string? imagePath, string? detectionKey = null);
}

public class FramingOverrideService : JsonFileRepository, IFramingOverrideService
{
    private List<ImageFramingOverride>? _cache;
    private int _cacheVersion;
    private readonly object _cacheStateLock = new();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly IAutoFramingService? _autoFraming;

    public FramingOverrideService(ILoggerFactory loggerFactory, IAutoFramingService? autoFraming = null)
        : base(Path.Combine(FileSystem.AppDataDirectory, "framing_overrides.json"), loggerFactory)
    {
        _autoFraming = autoFraming;
    }

    private async Task<List<ImageFramingOverride>> GetAllAsync()
    {
        lock (_cacheStateLock)
        {
            if (_cache != null)
                return _cache;
        }

        await _cacheLock.WaitAsync().ConfigureAwait(false);
        try
        {
            int version;
            lock (_cacheStateLock)
            {
                if (_cache != null)
                    return _cache;

                version = _cacheVersion;
            }

            var loaded = await ReadAsync<ImageFramingOverride>().ConfigureAwait(false);

            // Published only when no write invalidated the file while the read was in flight. The old
            // code cached whatever the read returned even if a save had replaced the file meanwhile,
            // so one slow read could put a stale list back permanently.
            lock (_cacheStateLock)
            {
                if (version == _cacheVersion)
                    _cache = loaded;
            }

            return loaded;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<ImageFramingConfig?> GetOverrideAsync(string collectionId, string imageKey)
    {
        if (string.IsNullOrEmpty(collectionId) || string.IsNullOrEmpty(imageKey))
            return null;

        var all = await GetAllAsync().ConfigureAwait(false);
        return all.FirstOrDefault(o =>
            string.Equals(o.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(o.ImageKey, imageKey, StringComparison.OrdinalIgnoreCase))?.Config;
    }

    public async Task SetOverrideAsync(string collectionId, string imageKey, ImageFramingConfig config)
    {
        if (string.IsNullOrEmpty(collectionId) || string.IsNullOrEmpty(imageKey))
            return;

        await ReadModifyWriteAsync<ImageFramingOverride>(items =>
        {
            items.RemoveAll(o =>
                string.Equals(o.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.ImageKey, imageKey, StringComparison.OrdinalIgnoreCase));
            items.Add(new ImageFramingOverride
            {
                CollectionId = collectionId,
                ImageKey = imageKey,
                Config = config
            });
            return items;
        }).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task RemoveOverrideAsync(string collectionId, string imageKey)
    {
        if (string.IsNullOrEmpty(collectionId) || string.IsNullOrEmpty(imageKey))
            return;

        await ReadModifyWriteAsync<ImageFramingOverride>(items =>
        {
            items.RemoveAll(o =>
                string.Equals(o.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.ImageKey, imageKey, StringComparison.OrdinalIgnoreCase));
            return items;
        }).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task RemoveAllForCollectionAsync(string collectionId)
    {
        if (string.IsNullOrEmpty(collectionId))
            return;

        await ReadModifyWriteAsync<ImageFramingOverride>(items =>
        {
            items.RemoveAll(o => string.Equals(o.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase));
            return items;
        }).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task PruneAsync(string collectionId, ISet<string> validKeys)
    {
        if (string.IsNullOrEmpty(collectionId) || validKeys == null)
            return;

        await ReadModifyWriteAsync<ImageFramingOverride>(items =>
        {
            items.RemoveAll(o =>
                string.Equals(o.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase) &&
                !validKeys.Contains(o.ImageKey));
            return items;
        }).ConfigureAwait(false);

        InvalidateCache();
    }

    public async Task<HashSet<string>> GetOverrideKeysAsync(string collectionId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(collectionId))
            return result;

        var all = await GetAllAsync().ConfigureAwait(false);
        foreach (var item in all)
        {
            if (string.Equals(item.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase))
                result.Add(item.ImageKey);
        }

        return result;
    }

    public async Task<ImageFramingConfig> ResolveFramingAsync(WallpaperCollection collection, string? imagePath, string? detectionKey = null)
    {
        // The apply path can be reached without a collection (for example from a receiver wake-up).
        // Framing is optional there, but dereferencing it used to be a NullReferenceException that
        // aborted the whole apply.
        if (collection == null)
            return new ImageFramingConfig();

        var resolved = collection.FramingConfig ?? new ImageFramingConfig();

        if (!string.IsNullOrEmpty(imagePath))
        {
            // The cache root makes ForPath trust the key embedded in a cloud cache file name; a local
            // file whose name merely looks like a hash is hashed normally instead.
            var key = Imaging.ImageKey.ForPath(imagePath, FileSystem.CacheDirectory);
            var overrideConfig = await GetOverrideAsync(collection.Id, key).ConfigureAwait(false);
            if (overrideConfig != null)
                resolved = overrideConfig;
        }

        // Smart auto-framing only ever refines the placement. A hand-framed override arrives here
        // as 'resolved' and is completed rather than discarded, so manual work always wins.
        if (_autoFraming != null && !string.IsNullOrEmpty(imagePath))
            return await _autoFraming.ResolveAsync(collection, imagePath, detectionKey, resolved).ConfigureAwait(false);

        return resolved;
    }

    private void InvalidateCache()
    {
        lock (_cacheStateLock)
        {
            _cache = null;
            _cacheVersion++;
        }
    }
}
