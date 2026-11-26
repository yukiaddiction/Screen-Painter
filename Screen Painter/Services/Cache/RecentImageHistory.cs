using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Services.Cache;

public interface IRecentImageHistory
{
    /// <summary>Newest first; index 0 is the most recent apply.</summary>
    Task<List<ShownImage>> GetRecentShownAsync(string collectionId, int maxEntries);

    /// <summary>Call only after a successful apply, so a failed one never counts as shown. The identity is derived from the path.</summary>
    Task RecordAppliedAsync(string collectionId, string? filePath);
}

/// <summary>
/// Per-collection memory of applied pictures, persisted because cached cloud copies are deleted after
/// apply and Android restarts the service often. Newest-first; the small file is rewritten whole.
/// </summary>
public class RecentImageHistory : IRecentImageHistory
{
    private readonly string _filePath;
    private readonly ILogger<RecentImageHistory> _logger;
    private readonly TimeSpan _maxAge;
    private readonly int _maxEntries;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, List<RecentImageEntry>>? _state;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public RecentImageHistory(
        string filePath,
        ILogger<RecentImageHistory> logger,
        TimeSpan maxAge,
        int maxEntries)
    {
        _filePath = filePath;
        _logger = logger;
        _maxAge = maxAge;
        _maxEntries = maxEntries < 1 ? 1 : maxEntries;
    }

    public async Task<List<ShownImage>> GetRecentShownAsync(string collectionId, int maxEntries)
    {
        if (string.IsNullOrEmpty(collectionId) || maxEntries <= 0)
            return new List<ShownImage>();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = LoadUnsafe(collectionId);
            if (entries.Count == 0)
                return new List<ShownImage>();

            PruneUnsafe(entries, DateTime.UtcNow);

            return entries
                .Take(maxEntries)
                .Select(e => new ShownImage(e.Key, e.AppliedAtUtc))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read recent-image history for {Id}", collectionId);
            return new List<ShownImage>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAppliedAsync(string collectionId, string? filePath)
    {
        if (string.IsNullOrEmpty(collectionId))
            return;

        var key = ImageIdentity.FromFilePath(filePath);
        if (string.IsNullOrEmpty(key))
            return;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = LoadStateUnsafe();
            if (!state.TryGetValue(collectionId, out var entries))
            {
                entries = new List<RecentImageEntry>();
                state[collectionId] = entries;
            }

            var now = DateTime.UtcNow;
            PruneUnsafe(entries, now);

            // Re-applying moves the picture to the front instead of adding a duplicate, keeping index = rotations since shown.
            entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            entries.Insert(0, new RecentImageEntry { Key = key, AppliedAtUtc = now });

            if (entries.Count > _maxEntries)
                entries.RemoveRange(_maxEntries, entries.Count - _maxEntries);

            SaveUnsafe(state);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record recent-image history for {Id}", collectionId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops deleted collections so the file can't grow without bound in a 24/7 service.</summary>
    public async Task PruneToValidIdsAsync(IEnumerable<string> validIds)
    {
        if (validIds == null)
            return;

        var valid = new HashSet<string>(validIds, StringComparer.OrdinalIgnoreCase);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = LoadStateUnsafe();
            var stale = state.Keys.Where(id => !valid.Contains(id)).ToList();
            if (stale.Count == 0)
                return;

            foreach (var id in stale)
                state.Remove(id);

            SaveUnsafe(state);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to prune recent-image history: {Message}", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<RecentImageEntry> LoadUnsafe(string collectionId)
    {
        var state = LoadStateUnsafe();
        return state.TryGetValue(collectionId, out var entries)
            ? entries
            : new List<RecentImageEntry>();
    }

    private void PruneUnsafe(List<RecentImageEntry> entries, DateTime nowUtc)
    {
        entries.RemoveAll(e =>
            string.IsNullOrEmpty(e.Key) ||
            e.AppliedAtUtc == default ||
            nowUtc - e.AppliedAtUtc > _maxAge);
    }

    private Dictionary<string, List<RecentImageEntry>> LoadStateUnsafe()
    {
        if (_state != null)
            return _state;

        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<RecentImageEntry>>>(json);
                if (loaded != null)
                {
                    // System.Text.Json deserializes with a case-sensitive comparer; ids are case-insensitive
                    // elsewhere, so without this a differently-cased id would start a second history.
                    _state = new Dictionary<string, List<RecentImageEntry>>(loaded, StringComparer.OrdinalIgnoreCase);
                    return _state;
                }
            }
        }
        catch (Exception ex)
        {
            // A corrupt file must not stop rotation; start over.
            _logger.LogWarning(ex, "Recent-image history could not be read — starting fresh");
        }

        _state = new Dictionary<string, List<RecentImageEntry>>(StringComparer.OrdinalIgnoreCase);
        return _state;
    }

    private void SaveUnsafe(Dictionary<string, List<RecentImageEntry>> state)
    {
        // Temp file + move: a write dying halfway used to leave a truncated file and lose every history.
        var tmpPath = _filePath + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(tmpPath, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmpPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
                // Best effort; a leftover temp file is harmless.
            }

            _logger.LogWarning(ex, "Recent-image history could not be saved");
        }
    }
}
