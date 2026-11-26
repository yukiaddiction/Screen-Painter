using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Services.Imaging;

/// <summary>
/// One cached detection. Its key is the composed key from <see cref="FaceDetectionCache.BuildKey"/>,
/// built on the stable image identity rather than a local file path.
/// </summary>
public class FaceDetectionEntry
{
    [JsonPropertyName("key")]
    public string DetectionKey { get; set; } = string.Empty;

    [JsonPropertyName("modelVersion")]
    public string ModelVersion { get; set; } = string.Empty;

    [JsonPropertyName("imageWidth")]
    public int ImageWidth { get; set; }

    [JsonPropertyName("imageHeight")]
    public int ImageHeight { get; set; }

    [JsonPropertyName("faces")]
    public FaceBox[] Faces { get; set; } = Array.Empty<FaceBox>();

    [JsonPropertyName("horizontalProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? HorizontalProfile { get; set; }

    [JsonPropertyName("verticalProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? VerticalProfile { get; set; }

    [JsonPropertyName("detectedAtUtc")]
    public DateTime DetectedAtUtc { get; set; }
}

/// <summary>
/// Persistent store of face detections, so each picture is analysed once and later applies are cache
/// hits. Held in memory behind one async gate, indexed both by composed key and by caller key, and
/// written to disk compactly with a 5-second debounce so a burst of detections costs one rewrite.
/// </summary>
public class FaceDetectionCache
{
    private readonly string _filePath;
    private readonly ILogger _logger;
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Dictionary<string, FaceDetectionEntry>? _entries;

    private Dictionary<string, List<FaceDetectionEntry>>? _entriesByCallerKey;

    private bool _loadFailed;

    private readonly ConcurrentDictionary<string, Task<FaceDetectionResult?>> _inFlight = new();

    private static readonly TimeSpan SaveDebounce = TimeSpan.FromSeconds(5);

    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;
    private CancellationTokenSource? _pendingSave;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public FaceDetectionCache(string filePath, ILogger logger, TimeSpan ttl, int maxEntries)
    {
        _filePath = filePath;
        _logger = logger;
        _ttl = ttl;
        _maxEntries = maxEntries;
    }

    /// <summary>
    /// Composes "{identity}|{w}x{h}|{model}"; size and model are in the key so a different decode or a
    /// bumped model never reuses stale geometry.
    /// </summary>
    public static string BuildKey(string detectionKey, int imageWidth, int imageHeight, string modelVersion)
    {
        if (string.IsNullOrEmpty(detectionKey))
            return string.Empty;

        return $"{detectionKey}|{imageWidth}x{imageHeight}|{modelVersion}";
    }

    /// <summary>
    /// Returns the cached detection, running the detector once on a miss. Concurrent callers for the
    /// same picture share one in-flight detection instead of running the model twice.
    /// </summary>
    public async Task<FaceDetectionResult?> GetOrDetectAsync(
        string detectionKey,
        string imagePath,
        AutoFramingOptions options,
        IFaceDetector detector,
        CancellationToken cancellationToken = default)
    {
        var hit = await TryGetArbitrarySizeAsync(detectionKey, FaceDetectorModel.Version).ConfigureAwait(false);
        if (hit != null)
            return hit;

        // File.Exists cannot vouch for a SAF URI; the detector opens it via the content resolver instead.
        if (string.IsNullOrEmpty(imagePath) || (!ImageKey.IsContentUri(imagePath) && !File.Exists(imagePath)))
            return null;

        // Single-flight: the first caller registers a task, later callers await it; a lost TryAdd race retries.
        string flightKey = detectionKey + "|" + FaceDetectorModel.Version;
        while (true)
        {
            if (_inFlight.TryGetValue(flightKey, out var running))
                return await running.ConfigureAwait(false);

            var completion = new TaskCompletionSource<FaceDetectionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_inFlight.TryAdd(flightKey, completion.Task))
                continue;

            try
            {
                var detected = await DetectAndStoreAsync(detectionKey, imagePath, options, detector, cancellationToken)
                    .ConfigureAwait(false);
                completion.TrySetResult(detected);
                return detected;
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
                throw;
            }
            finally
            {
                _inFlight.TryRemove(flightKey, out _);
            }
        }
    }

    /// <summary>Runs the detector under the configured timeout; any failure becomes <c>null</c> and is not cached.</summary>
    private async Task<FaceDetectionResult?> DetectAndStoreAsync(
        string detectionKey,
        string imagePath,
        AutoFramingOptions options,
        IFaceDetector detector,
        CancellationToken cancellationToken)
    {
        // Content URIs have no FileInfo, so the minimum-size gate applies to real files only.
        if (!ImageKey.IsContentUri(imagePath))
        {
            try
            {
                var info = new FileInfo(imagePath);
                if (info.Length < Math.Max(0, options?.MinFileSizeBytes ?? 0))
                    return null;
            }
            catch
            {
                return null;
            }
        }

        FaceDetectionResult? detected;
        try
        {
            var timeoutMs = Math.Max(0, options?.DetectionTimeoutMs ?? 0);
            if (timeoutMs > 0)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeoutMs);
                detected = await detector.DetectAsync(imagePath, options!, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                detected = await detector.DetectAsync(imagePath, options!, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Face detection failed for {File}", Path.GetFileName(imagePath));
            return null;
        }

        // Measuring nothing is a failure, not "no faces"; caching it would suppress detection for good.
        if (detected == null || !detected.IsUsable)
            return null;

        await StoreAsync(detectionKey, detected.ImageWidth, detected.ImageHeight,
            FaceDetectorModel.Version, detected.Faces,
            detected.HorizontalProfile, detected.VerticalProfile).ConfigureAwait(false);

        return detected;
    }

    /// <summary>
    /// Lookup for when the caller doesn't know the decoded size yet: the newest unexpired entry of
    /// any size for this picture and model version.
    /// </summary>
    public async Task<FaceDetectionResult?> TryGetArbitrarySizeAsync(string detectionKey, string modelVersion)
    {
        if (string.IsNullOrEmpty(detectionKey))
            return null;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await LoadUnlockedAsync().ConfigureAwait(false);
            if (_entriesByCallerKey == null ||
                !_entriesByCallerKey.TryGetValue(detectionKey, out var candidates) ||
                candidates.Count == 0)
            {
                return null;
            }

            var cutoff = DateTime.UtcNow - _ttl;
            FaceDetectionEntry? match = null;

            foreach (var candidate in candidates)
            {
                if (!string.Equals(candidate.ModelVersion, modelVersion, StringComparison.Ordinal) ||
                    candidate.DetectedAtUtc < cutoff ||
                    candidate.ImageWidth <= 0 || candidate.ImageHeight <= 0)
                {
                    continue;
                }

                if (match == null || candidate.DetectedAtUtc > match.DetectedAtUtc)
                    match = candidate;
            }

            return match == null ? null : ToResult(match);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StoreAsync(
        string detectionKey,
        int imageWidth,
        int imageHeight,
        string modelVersion,
        IReadOnlyList<FaceBox> faces,
        float[]? horizontalProfile = null,
        float[]? verticalProfile = null)
    {
        var key = BuildKey(detectionKey, imageWidth, imageHeight, modelVersion);
        if (key.Length == 0)
            return;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = await LoadUnlockedAsync().ConfigureAwait(false);
            var cutoff = DateTime.UtcNow - _ttl;

            RemoveWhereUnlocked(e =>
                string.Equals(e.DetectionKey, key, StringComparison.Ordinal) ||
                e.DetectedAtUtc < cutoff);

            entries[key] = new FaceDetectionEntry
            {
                DetectionKey = key,
                ModelVersion = modelVersion,
                ImageWidth = imageWidth,
                ImageHeight = imageHeight,
                Faces = faces?.ToArray() ?? Array.Empty<FaceBox>(),
                HorizontalProfile = horizontalProfile is { Length: > 0 } ? horizontalProfile.ToArray() : null,
                VerticalProfile = verticalProfile is { Length: > 0 } ? verticalProfile.ToArray() : null,
                DetectedAtUtc = DateTime.UtcNow
            };

            PruneUnlocked();
            RebuildCallerKeyIndexUnlocked();
            _dirty = true;

            if (DateTime.UtcNow - _lastSaveUtc >= SaveDebounce)
                await FlushLockedAsync().ConfigureAwait(false);
            else
                ScheduleSaveLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // After an unread (not corrupt) file, clearing would overwrite possibly recoverable data.
            if (_loadFailed)
                return;

            _entries = new Dictionary<string, FaceDetectionEntry>(StringComparer.Ordinal);
            _entriesByCallerKey = new Dictionary<string, List<FaceDetectionEntry>>(StringComparer.Ordinal);
            _dirty = true;
            await FlushLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CountAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = await LoadUnlockedAsync().ConfigureAwait(false);
            var cutoff = DateTime.UtcNow - _ttl;
            return entries.Values.Count(e => e.DetectedAtUtc >= cutoff);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes whatever the debounce is holding; Android may kill a stopped app before the timer fires.</summary>
    public async Task FlushAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await FlushLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static FaceDetectionResult ToResult(FaceDetectionEntry entry)
        => new()
        {
            Faces = entry.Faces ?? Array.Empty<FaceBox>(),
            ImageWidth = entry.ImageWidth,
            ImageHeight = entry.ImageHeight,
            HorizontalProfile = entry.HorizontalProfile,
            VerticalProfile = entry.VerticalProfile
        };

    /// <summary>
    /// Lazily loads the file; the caller must hold the gate. Corrupt JSON is quarantined and the cache
    /// starts empty; any other read error returns empty for now and blocks saves until a retry succeeds.
    /// </summary>
    private async Task<Dictionary<string, FaceDetectionEntry>> LoadUnlockedAsync()
    {
        if (_entries != null)
            return _entries;

        try
        {
            if (File.Exists(_filePath))
            {
                var json = await File.ReadAllTextAsync(_filePath).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<List<FaceDetectionEntry>>(json);
                if (parsed != null)
                {
                    // Detections from another model version can never match, so they are dropped on load.
                    int dropped = parsed.RemoveAll(e =>
                        e == null || !string.Equals(e.ModelVersion, FaceDetectorModel.Version, StringComparison.Ordinal));
                    if (dropped > 0)
                        _logger?.LogInformation("Dropped {Count} cached detections from a different model version", dropped);

                    _entries = BuildIndex(parsed);
                    RebuildCallerKeyIndexUnlocked();
                    _loadFailed = false;
                    return _entries;
                }

                QuarantineCorruptFile();
            }
        }
        catch (JsonException ex)
        {
            _logger?.LogError(ex, "Failed to read face detection cache");
            QuarantineCorruptFile();
            _loadFailed = false;
        }
        catch (Exception ex)
        {
            // A transient IO failure must not quarantine good data: leave _entries null so the next call retries.
            _logger?.LogError(ex, "Failed to read face detection cache — retrying later");
            _loadFailed = true;
            return new Dictionary<string, FaceDetectionEntry>(StringComparer.Ordinal);
        }

        _entries = new Dictionary<string, FaceDetectionEntry>(StringComparer.Ordinal);
        _entriesByCallerKey = new Dictionary<string, List<FaceDetectionEntry>>(StringComparer.Ordinal);
        _loadFailed = false;
        return _entries;
    }

    private static Dictionary<string, FaceDetectionEntry> BuildIndex(List<FaceDetectionEntry> parsed)
    {
        var index = new Dictionary<string, FaceDetectionEntry>(Math.Max(4, parsed.Count), StringComparer.Ordinal);
        foreach (var entry in parsed)
        {
            if (entry == null || string.IsNullOrEmpty(entry.DetectionKey))
                continue;

            // Older files can hold duplicate keys; keep the newest.
            if (!index.TryGetValue(entry.DetectionKey, out var existing) ||
                entry.DetectedAtUtc > existing.DetectedAtUtc)
            {
                index[entry.DetectionKey] = entry;
            }
        }

        return index;
    }

    private void QuarantineCorruptFile()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;

            var corruptPath = _filePath + ".corrupt";
            File.Move(_filePath, corruptPath, overwrite: true);
            _logger?.LogWarning("Quarantined corrupt face detection cache -> {CorruptName}",
                Path.GetFileName(corruptPath));
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to quarantine corrupt face detection cache");
        }
    }

    private void RemoveWhereUnlocked(Func<FaceDetectionEntry, bool> predicate)
    {
        if (_entries == null)
            return;

        var keys = new List<string>();
        foreach (var pair in _entries)
        {
            if (predicate(pair.Value))
                keys.Add(pair.Key);
        }

        foreach (var key in keys)
            _entries.Remove(key);
    }

    /// <summary>Caps the cache at the newest <c>_maxEntries</c> detections.</summary>
    private void PruneUnlocked()
    {
        if (_entries == null || _maxEntries <= 0 || _entries.Count <= _maxEntries)
            return;

        var keep = _entries.Values
            .OrderByDescending(e => e.DetectedAtUtc)
            .Take(_maxEntries)
            .ToList();

        var pruned = new Dictionary<string, FaceDetectionEntry>(keep.Count, StringComparer.Ordinal);
        foreach (var entry in keep)
            pruned[entry.DetectionKey] = entry;

        _entries = pruned;
    }

    private void RebuildCallerKeyIndexUnlocked()
    {
        var index = new Dictionary<string, List<FaceDetectionEntry>>(StringComparer.Ordinal);

        if (_entries != null)
        {
            foreach (var entry in _entries.Values)
            {
                var callerKey = GetCallerKey(entry);
                if (callerKey.Length == 0)
                    continue;

                if (!index.TryGetValue(callerKey, out var variants))
                {
                    variants = new List<FaceDetectionEntry>(1);
                    index[callerKey] = variants;
                }

                variants.Add(entry);
            }
        }

        _entriesByCallerKey = index;
    }

    /// <summary>
    /// Recovers the caller's identity by stripping the "|{w}x{h}|{model}" suffix, which is rebuilt
    /// from the entry's own fields; an entry whose key doesn't end that way is skipped.
    /// </summary>
    private static string GetCallerKey(FaceDetectionEntry entry)
    {
        if (string.IsNullOrEmpty(entry.DetectionKey))
            return string.Empty;

        var suffix = $"|{entry.ImageWidth}x{entry.ImageHeight}|{entry.ModelVersion}";
        if (entry.DetectionKey.Length <= suffix.Length ||
            !entry.DetectionKey.EndsWith(suffix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return entry.DetectionKey.Substring(0, entry.DetectionKey.Length - suffix.Length);
    }

    /// <summary>Arms the single debounce timer; stores inside the window join it.</summary>
    private void ScheduleSaveLocked()
    {
        if (_pendingSave != null)
            return;

        var cts = new CancellationTokenSource();
        _pendingSave = cts;

        // Fire-and-forget so the store doesn't wait out the debounce; the callee disposes the source.
        _ = FlushAfterDebounceAsync(cts);
    }

    private async Task FlushAfterDebounceAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(SaveDebounce, cts.Token).ConfigureAwait(false);
            await FlushAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by an immediate save or a clear.
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to flush face detection cache");
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void CancelPendingSaveLocked()
    {
        var pending = _pendingSave;
        _pendingSave = null;
        pending?.Cancel();
    }

    /// <summary>Caller holds the gate. Cancels any pending debounced save, then writes if dirty.</summary>
    private async Task FlushLockedAsync()
    {
        CancelPendingSaveLocked();

        if (!_dirty)
            return;

        if (await SaveUnlockedAsync().ConfigureAwait(false))
        {
            _dirty = false;
            _lastSaveUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Atomic write via a temp file. Refused while the last load failed, so an unread file is never
    /// replaced by only what this session knows.
    /// </summary>
    private async Task<bool> SaveUnlockedAsync()
    {
        if (_loadFailed)
        {
            _logger?.LogWarning("Skipping face detection cache save — the previous read failed and the file was not overwritten");
            return false;
        }

        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var entries = _entries?.Values.OrderBy(e => e.DetectedAtUtc).ToList()
                ?? new List<FaceDetectionEntry>();
            var json = JsonSerializer.Serialize(entries, JsonOptions);
            var tmpPath = _filePath + ".tmp";

            await File.WriteAllTextAsync(tmpPath, json).ConfigureAwait(false);

            try
            {
                if (File.Exists(_filePath))
                    File.Replace(tmpPath, _filePath, null);
                else
                    File.Move(tmpPath, _filePath);
            }
            catch
            {
                // File.Replace fails on some filesystems; an overwriting move still lands.
                File.Move(tmpPath, _filePath, overwrite: true);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to write face detection cache");
            return false;
        }
    }
}
