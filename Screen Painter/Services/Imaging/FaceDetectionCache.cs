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
/// One cached detection outcome.
///
/// <para>
/// <see cref="DetectionKey"/> is the stable identity of the image, <b>not</b> a local file path.
/// Cloud images are deleted from the cache directory after every apply and re-downloaded under
/// the same name, so a path-keyed cache would never hit for them; the remote identifier survives
/// that cycle. The image dimensions are part of the key because normalized face boxes are only
/// meaningful against the bitmap they were measured on.
/// </para>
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

    [JsonPropertyName("detectedAtUtc")]
    public DateTime DetectedAtUtc { get; set; }
}

/// <summary>
/// Persistent store of face detection outcomes, so a wallpaper is analysed once and every later
/// apply is a cache hit. This is the "learning" the feature relies on: the app accumulates
/// knowledge of which images contain a face and where, instead of re-inferring on every rotation.
/// </summary>
public class FaceDetectionCache
{
    private readonly string _filePath;
    private readonly ILogger _logger;
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// The whole cache in memory, keyed by the composed detection key. Lookups used to walk a list
    /// entry by entry under the lock; the dictionary makes the common exact-key hit independent of
    /// how many pictures have been learned.
    /// </summary>
    private Dictionary<string, FaceDetectionEntry>? _entries;

    /// <summary>
    /// The same entries grouped by the caller's detection key (the composed dimensions/model suffix
    /// stripped off). <see cref="TryGetArbitrarySizeAsync"/> cannot know the dimensions in advance,
    /// so it needs every variant of one picture; this index keeps that from meaning a scan of the
    /// entire cache.
    /// </summary>
    private Dictionary<string, List<FaceDetectionEntry>>? _entriesByCallerKey;

    /// <summary>
    /// Set when the last load failed for a reason that is not corruption. While it is set, saves are
    /// refused: the file still holds detections nobody could read, and overwriting it would turn one
    /// transient IO failure into permanent data loss.
    /// </summary>
    private bool _loadFailed;

    /// <summary>Detections currently running, so a second caller for the same picture joins instead of repeating it.</summary>
    private readonly ConcurrentDictionary<string, Task<FaceDetectionResult?>> _inFlight = new();

    /// <summary>
    /// Writes are coalesced. A refill analyses several freshly downloaded pictures in a row, and
    /// rewriting the whole JSON file once per picture made a batch quadratic in file size. A save
    /// that follows a quiet period is written immediately — a second instance, or the next process
    /// start, has to see what this one just learned — while saves inside the window are folded into
    /// one write.
    /// </summary>
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromSeconds(5);

    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;
    private CancellationTokenSource? _pendingSave;

    /// <summary>
    /// Compact on purpose: this file is read by the app, not by a person, and the indentation only
    /// made every debounced rewrite larger.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public FaceDetectionCache(string filePath, ILogger logger, TimeSpan ttl, int maxEntries)
    {
        _filePath = filePath;
        _logger = logger;
        _ttl = ttl;
        _maxEntries = maxEntries;
    }

    /// <summary>Composes the stable cache key for a detection target.</summary>
    public static string BuildKey(string detectionKey, int imageWidth, int imageHeight, string modelVersion)
    {
        if (string.IsNullOrEmpty(detectionKey))
            return string.Empty;

        return $"{detectionKey}|{imageWidth}x{imageHeight}|{modelVersion}";
    }

    /// <summary>
    /// Returns the cached detection for this image, running the detector once on a miss.
    ///
    /// <para>
    /// Detection is best-effort by contract: a missing, unreadable or too-small file, a hung
    /// detector, and any thrown exception all resolve to <c>null</c> rather than propagating, so
    /// auto-framing can never break the wallpaper apply that triggered it.
    /// </para>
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

        if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
            return null;

        // Two callers can ask for the same picture at the same moment (a fast apply racing the
        // cache refill). They share one detection instead of running the model twice over the same
        // bitmap and writing the result twice.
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

    private async Task<FaceDetectionResult?> DetectAndStoreAsync(
        string detectionKey,
        string imagePath,
        AutoFramingOptions options,
        IFaceDetector detector,
        CancellationToken cancellationToken)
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

        // A detector that measured nothing is a failure, not an empty result: caching it would
        // permanently suppress detection for this image.
        if (detected == null || !detected.IsUsable)
            return null;

        await StoreAsync(detectionKey, detected.ImageWidth, detected.ImageHeight,
            FaceDetectorModel.Version, detected.Faces).ConfigureAwait(false);

        return detected;
    }

    /// <summary>
    /// Looks up a detection when the caller does not know the cached dimensions yet. The stored
    /// dimensions are authoritative and are returned alongside the faces.
    ///
    /// <para>
    /// The model version is part of the match: normalized boxes are that model's opinion, so a
    /// bumped model must re-detect instead of reusing geometry from an older one.
    /// </para>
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

    public async Task<FaceDetectionResult?> TryGetAsync(
        string detectionKey,
        int imageWidth,
        int imageHeight,
        string modelVersion)
    {
        var key = BuildKey(detectionKey, imageWidth, imageHeight, modelVersion);
        if (key.Length == 0)
            return null;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = await LoadUnlockedAsync().ConfigureAwait(false);
            if (!entries.TryGetValue(key, out var match))
                return null;

            return match.DetectedAtUtc < DateTime.UtcNow - _ttl ? null : ToResult(match);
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
        IReadOnlyList<FaceBox> faces)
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

    /// <summary>Drops every cached detection. Used when the model or its tunables change.</summary>
    public async Task ClearAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Nothing may be cleared while the previous contents could not be read: the save below
            // would replace a file that may still be recoverable with an empty list.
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

    /// <summary>
    /// Writes any detection the debounce window is still holding. Called when the app stops: Android
    /// may kill a stopped process, and the last few seconds of learned detections would otherwise be
    /// lost for nothing.
    /// </summary>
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
            ImageHeight = entry.ImageHeight
        };

    /// <summary>
    /// The cache read under the gate. Readers used to receive the shared list and the gate was
    /// released immediately, so LINQ could enumerate it while StoreAsync mutated it; every lookup now
    /// holds the gate until it has its answer, which is the same guarantee without copying the whole
    /// cache on each call.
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
                    // Entries from a different model cannot answer this build's questions, so they
                    // are dropped on load rather than lingering and matching by prefix.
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
            // Not corruption: a locked or briefly unreadable file must not cost every cached
            // detection. Answer this call with nothing and keep the file; the next call retries the
            // read instead of quarantining good data because one IO moment failed. Saves stay blocked
            // until that retry succeeds, so this cannot silently overwrite the unread file.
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

            // One row per key is the invariant, but an older file can hold two: keep the newest.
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

    private void PruneUnlocked()
    {
        if (_entries == null || _maxEntries <= 0 || _entries.Count <= _maxEntries)
            return;

        // Newest first, so the least recently detected entries fall off first.
        var keep = _entries.Values
            .OrderByDescending(e => e.DetectedAtUtc)
            .Take(_maxEntries)
            .ToList();

        var pruned = new Dictionary<string, FaceDetectionEntry>(keep.Count, StringComparer.Ordinal);
        foreach (var entry in keep)
            pruned[entry.DetectionKey] = entry;

        _entries = pruned;
    }

    /// <summary>
    /// Regroups the entries by the caller's detection key. The composed key ends with
    /// "|{width}x{height}|{model}", which is reproducible from the entry itself, so the caller's
    /// key is the remainder before that suffix.
    /// </summary>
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

    /// <summary>Arms the one debounce timer. A second store inside the window joins it.</summary>
    private void ScheduleSaveLocked()
    {
        if (_pendingSave != null)
            return;

        var cts = new CancellationTokenSource();
        _pendingSave = cts;

        // Not awaited on purpose: the store that scheduled it must not wait five seconds for a save
        // whose whole point is not to run yet. FlushAfterDebounceAsync disposes the source.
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

    /// <summary>Writes the cache if it holds unsaved work. The caller holds the gate.</summary>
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

    private async Task<bool> SaveUnlockedAsync()
    {
        // A read failure that was not corruption left data nobody could read. Saving now would
        // replace it with only what this session knows, so writes wait for a successful reload.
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
                // File.Replace can fail on some filesystems; an overwriting move still lands.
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
