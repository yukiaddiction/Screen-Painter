using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Models;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Services.Storage;

public sealed class CloudFolderIndexDocument
{
    [JsonPropertyName("savedUtc")]
    public DateTime SavedUtc { get; set; }

    [JsonPropertyName("identifiers")]
    public List<string> Identifiers { get; set; } = new();
}

public interface ICloudFolderIndexCache
{
    Task<List<string>?> TryGetAsync(StorageType storageType, FolderSource folder, string normalizedTarget);
    Task StoreAsync(StorageType storageType, FolderSource folder, string normalizedTarget, IReadOnlyList<string> identifiers);
    void Invalidate(StorageType storageType, FolderSource folder, string normalizedTarget);
}

/// <summary>
/// Two-tier (RAM + disk JSON) cache of remote cloud folder image listings. Survives Android process
/// restarts so WebDAV doesn't re-walk deep directory trees and OAuth doesn't re-query on every refill.
/// </summary>
public sealed class CloudFolderIndexCache : ICloudFolderIndexCache
{
    private const int MaxMemoryEntries = 32;

    private static readonly JsonDocumentStoreOptions StoreOptions = new()
    {
        QuarantineOnCorruptJson = false,
        BlockSaveAfterFailedLoad = false,
        Indented = false
    };

    private readonly string _cacheDir;
    private readonly TimeSpan _ttl;
    private readonly IFileStore _files;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;

    private readonly ConcurrentDictionary<string, CloudFolderIndexDocument> _memory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonDocumentStore<CloudFolderIndexDocument>> _stores = new(StringComparer.Ordinal);

    public CloudFolderIndexCache(
        string cacheDirectory,
        TimeSpan ttl,
        IFileStore? files = null,
        ILogger? logger = null,
        Func<DateTime>? utcNow = null)
    {
        _cacheDir = cacheDirectory ?? throw new ArgumentNullException(nameof(cacheDirectory));
        _ttl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromMinutes(1);
        _files = files ?? SystemFileStore.Instance;
        _logger = logger ?? NullLogger.Instance;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<List<string>?> TryGetAsync(StorageType storageType, FolderSource folder, string normalizedTarget)
    {
        if (folder == null || string.IsNullOrEmpty(normalizedTarget))
            return null;

        var key = BuildCacheKey(storageType, folder, normalizedTarget);
        var now = _utcNow();

        if (_memory.TryGetValue(key, out var memDoc))
        {
            if (IsFresh(memDoc, now))
                return new List<string>(memDoc.Identifiers);

            _memory.TryRemove(key, out _);
        }

        try
        {
            var diskDoc = await GetStore(key).LoadAsync().ConfigureAwait(false);
            if (diskDoc != null && IsFresh(diskDoc, now))
            {
                PutMemory(key, diskDoc, now);
                return new List<string>(diskDoc.Identifiers);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cloud folder index read failed for {Folder}; falling back to remote listing", folder.Name);
        }

        return null;
    }

    public async Task StoreAsync(StorageType storageType, FolderSource folder, string normalizedTarget, IReadOnlyList<string> identifiers)
    {
        if (folder == null || string.IsNullOrEmpty(normalizedTarget) || identifiers == null || identifiers.Count == 0)
            return;

        var key = BuildCacheKey(storageType, folder, normalizedTarget);
        var now = _utcNow();
        var doc = new CloudFolderIndexDocument
        {
            SavedUtc = now,
            Identifiers = identifiers.ToList()
        };

        PutMemory(key, doc, now);

        try
        {
            await GetStore(key).SaveAsync(doc).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cloud folder index save failed for {Folder}; keeping in-memory copy only", folder.Name);
        }
    }

    public void Invalidate(StorageType storageType, FolderSource folder, string normalizedTarget)
    {
        if (folder == null || string.IsNullOrEmpty(normalizedTarget))
            return;

        var key = BuildCacheKey(storageType, folder, normalizedTarget);
        _memory.TryRemove(key, out _);

        try
        {
            var path = GetFilePath(key);
            if (_files.Exists(path))
                _files.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cloud folder index invalidation failed for {Folder}", folder.Name);
        }
    }

    private bool IsFresh(CloudFolderIndexDocument doc, DateTime nowUtc)
        => doc.Identifiers is { Count: > 0 }
           && doc.SavedUtc != default
           && nowUtc - doc.SavedUtc <= _ttl;

    private static string BuildCacheKey(StorageType storageType, FolderSource folder, string normalizedTarget)
    {
        var raw = string.IsNullOrEmpty(folder.Id)
            ? $"{storageType}|{normalizedTarget}"
            : $"{storageType}|{folder.Id}|{normalizedTarget}";
        return ImageKey.Compute(raw);
    }

    private string GetFilePath(string key) => Path.Combine(_cacheDir, $"{key}.json");

    private JsonDocumentStore<CloudFolderIndexDocument> GetStore(string key)
        => _stores.GetOrAdd(key, k => new JsonDocumentStore<CloudFolderIndexDocument>(
            GetFilePath(k), StoreOptions, _files, _logger));

    private void PutMemory(string key, CloudFolderIndexDocument doc, DateTime nowUtc)
    {
        _memory[key] = doc;
        if (_memory.Count <= MaxMemoryEntries)
            return;

        foreach (var entry in _memory)
        {
            if (!IsFresh(entry.Value, nowUtc))
                _memory.TryRemove(entry.Key, out _);
        }

        foreach (var entry in _memory)
        {
            if (_memory.Count <= MaxMemoryEntries)
                break;

            if (!string.Equals(entry.Key, key, StringComparison.Ordinal))
                _memory.TryRemove(entry.Key, out _);
        }
    }
}
