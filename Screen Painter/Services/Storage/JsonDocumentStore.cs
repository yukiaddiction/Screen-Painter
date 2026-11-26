using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Flags are <c>required</c> so each caller states its policy: a cache may treat bad reads as empty, but a
/// user-data file must set <c>BlockSaveAfterFailedLoad</c> so a save never overwrites contents it couldn't read.
/// </summary>
public sealed class JsonDocumentStoreOptions
{
    public required bool QuarantineOnCorruptJson { get; init; }

    public required bool BlockSaveAfterFailedLoad { get; init; }

    public required bool Indented { get; init; }

    public int QuarantineRetention { get; init; } = 3;
}

/// <summary>
/// One JSON file with distinct failure handling: missing = no document; invalid JSON = corrupt (quarantined
/// or left for the next save); unreadable = rethrown and, if configured, blocks saves so data isn't overwritten.
/// Kept MAUI-free so unit tests can drive it with an <see cref="IFileStore"/> double.
/// </summary>
public sealed class JsonDocumentStore<T>
    where T : class
{
    private readonly string _filePath;
    private readonly IFileStore _files;
    private readonly ILogger _logger;
    private readonly JsonDocumentStoreOptions _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private bool _loadFailed;

    public JsonDocumentStore(
        string filePath,
        JsonDocumentStoreOptions options,
        IFileStore? files = null,
        ILogger? logger = null)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.QuarantineRetention < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "QuarantineRetention must be at least 1.");

        _files = files ?? SystemFileStore.Instance;
        _logger = logger ?? NullLogger.Instance;
        _jsonOptions = new JsonSerializerOptions { WriteIndented = options.Indented };
    }

    private string FileName => Path.GetFileName(_filePath);

    /// <summary>Null for a missing or corrupt file; any other read failure is rethrown so "unreadable" never looks like "empty".</summary>
    public async Task<T?> LoadAsync()
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return await LoadCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<T?> LoadCoreAsync()
    {
        if (!_files.Exists(_filePath))
        {
            _loadFailed = false;
            return null;
        }

        string json;
        try
        {
            json = await _files.ReadAllTextAsync(_filePath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Latch so a later save can't overwrite data that still exists but couldn't be read.
            _loadFailed = true;
            _logger.LogError(ex, "Failed to read {FileName}; its contents are left untouched", FileName);
            throw;
        }

        _loadFailed = false;

        try
        {
            return JsonSerializer.Deserialize<T>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            if (_options.QuarantineOnCorruptJson)
                QuarantineCorruptFile(ex);
            else
                _logger.LogWarning(ex, "{FileName} is not valid JSON; leaving it in place", FileName);

            return null;
        }
    }

    /// <summary>
    /// Writes via temp file + atomic replace. Failures propagate because only the caller knows whether a lost
    /// write matters; throws <see cref="InvalidOperationException"/> while latched by a failed load.
    /// </summary>
    public async Task SaveAsync(T document)
    {
        if (document is null)
            throw new ArgumentNullException(nameof(document));

        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_loadFailed && _options.BlockSaveAfterFailedLoad)
            {
                throw new InvalidOperationException(
                    $"Refusing to save {FileName}: the last read failed, so its contents are unknown.");
            }

            string json = JsonSerializer.Serialize(document, _jsonOptions);
            string tmpPath = _filePath + ".tmp";
            string bakPath = _filePath + ".bak";

            await _files.WriteAllTextAsync(tmpPath, json).ConfigureAwait(false);

            try
            {
                if (_files.Exists(_filePath))
                    _files.Replace(tmpPath, _filePath, bakPath);
                else
                    _files.Move(tmpPath, _filePath, overwrite: false);
            }
            catch (Exception ex)
            {
                // File.Replace is unsupported on some filesystems; an overwriting move is close enough.
                _logger.LogDebug(ex, "Atomic replace of {FileName} failed; falling back to a move", FileName);
                _files.Move(tmpPath, _filePath, overwrite: true);
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>Keeps the corrupt file as evidence; pruned so repeated corruption can't fill the data directory.</summary>
    private void QuarantineCorruptFile(Exception cause)
    {
        try
        {
            if (!_files.Exists(_filePath))
                return;

            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            string corruptPath = _filePath + ".corrupt-" + stamp;

            _files.Move(_filePath, corruptPath, overwrite: true);
            _logger.LogWarning(cause, "Quarantined unreadable data file {FileName} -> {CorruptName}",
                FileName, Path.GetFileName(corruptPath));

            PruneQuarantinedCopies();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to quarantine unreadable data file {FileName}", FileName);
        }
    }

    private void PruneQuarantinedCopies()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_filePath);
            if (string.IsNullOrEmpty(directory))
                return;

            // Ordinal sort is chronological because the timestamp suffix is fixed-width.
            var stale = new List<string>(_files.ListFiles(directory, FileName + ".corrupt-*"));
            stale.Sort(StringComparer.Ordinal);
            int drop = stale.Count - _options.QuarantineRetention;
            for (int i = 0; i < drop; i++)
                _files.Delete(stale[i]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to prune quarantined copies of {FileName}", FileName);
        }
    }
}
