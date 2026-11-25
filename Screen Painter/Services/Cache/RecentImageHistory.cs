using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// What the repeat rule is told about the pictures already shown, and the one call that records a
/// new sighting.
/// </summary>
public interface IRecentImageHistory
{
    /// <summary>
    /// The last <paramref name="maxEntries"/> applied pictures for a collection, newest first.
    /// Returns an empty list when this collection has no history yet.
    /// </summary>
    Task<List<ShownImage>> GetRecentShownAsync(string collectionId, int maxEntries);

    /// <summary>
    /// Records that a picture has just been applied. Called after the wallpaper service reports
    /// success, so a failed apply never counts as "shown". Callers pass the local file path and the
    /// stable identity is derived from it.
    /// </summary>
    Task RecordAppliedAsync(string collectionId, string? filePath);
}

/// <summary>
/// Persistent memory of which pictures were applied, per collection.
///
/// <para>
/// The memory has to outlive the process for two reasons. A cloud picture's cached copy is deleted
/// after a successful apply, so nothing on disk remembers it; and Android restarts the foreground
/// service often, so an in-memory list would forget the last rotation on every restart and let the
/// same picture return immediately.
/// </para>
///
/// <para>
/// Entries are stored newest-first, because that ordering is what the repeat rule counts rotations
/// with. The file lives beside <c>face_detections.json</c> in the app data directory and is written
/// whole — the list is capped at a few dozen entries, so rewriting it is cheaper than the bookkeeping
/// a partial update would need.
/// </para>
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

            // One entry per picture: re-applying a picture moves it to the front rather than
            // adding a second sighting, so "rotations since shown" stays a true rotation count.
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

    /// <summary>
    /// Drops entries for collections that no longer exist (deleted), keeping the file from growing
    /// without bound over the lifetime of a 24/7 service.
    /// </summary>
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
                    // System.Text.Json rebuilds the dictionary with its default case-sensitive
                    // comparer. Collection ids are compared case-insensitively everywhere else, so
                    // without this a differently-cased id silently starts a second history and the
                    // repeat rule forgets what it had just shown.
                    _state = new Dictionary<string, List<RecentImageEntry>>(loaded, StringComparer.OrdinalIgnoreCase);
                    return _state;
                }
            }
        }
        catch (Exception ex)
        {
            // A corrupt file must not stop wallpaper rotation; start over instead.
            _logger.LogWarning(ex, "Recent-image history could not be read — starting fresh");
        }

        _state = new Dictionary<string, List<RecentImageEntry>>(StringComparer.OrdinalIgnoreCase);
        return _state;
    }

    private void SaveUnsafe(Dictionary<string, List<RecentImageEntry>> state)
    {
        // Written to a temporary name and moved into place: a write that dies halfway used to leave
        // a truncated file that the next start read as corrupt, losing every collection's history.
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
                // Best effort only — the temp file is harmless if it outlives this failed save.
            }

            _logger.LogWarning(ex, "Recent-image history could not be saved");
        }
    }
}
