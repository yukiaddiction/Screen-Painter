using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Services;

/// <summary>
/// A JSON list in one file. Bad reads are kept apart because conflating them destroyed user data:
/// missing = empty list, not JSON = quarantined, unreadable = error that also blocks the next save.
/// Kept MAUI-free so it compile-links into the unit tests.
/// </summary>
public abstract class JsonFileRepository
{
    private const int QuarantineRetention = 3;

    private readonly string _filePath;
    private readonly IFileStore _files;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private bool _loadFailed;

    protected readonly ILogger _logger;

    protected JsonFileRepository(string filePath, ILoggerFactory loggerFactory, IFileStore? files = null)
    {
        _filePath = filePath;
        _files = files ?? SystemFileStore.Instance;
        _logger = loggerFactory.CreateLogger(GetType());
    }

    private string FileName => Path.GetFileName(_filePath);

    protected async Task<List<T>> ReadAsync<T>()
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return await ReadCoreAsync<T>().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<List<T>> ReadCoreAsync<T>()
    {
        if (!_files.Exists(_filePath))
        {
            _loadFailed = false;
            return new List<T>();
        }

        string json;
        try
        {
            json = await _files.ReadAllTextAsync(_filePath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Unreadable is not empty: latch the failure so a save can't overwrite data that still exists.
            _loadFailed = true;
            _logger.LogError(ex, "Failed to read {FileName}; its contents are left untouched", FileName);
            throw;
        }

        _loadFailed = false;

        if (TryDeserialize<T>(json, out var items))
            return items;

        QuarantineCorruptFile();
        return new List<T>();
    }

    private static bool TryDeserialize<T>(string json, out List<T> items)
    {
        try
        {
            items = JsonSerializer.Deserialize<List<T>>(json) ?? new List<T>();
            return true;
        }
        catch (JsonException)
        {
            items = new List<T>();
            return false;
        }
    }

    /// <summary>
    /// Moves a corrupt file aside under a timestamped name so later writes start clean without
    /// destroying the evidence; old copies are pruned so repeated corruption can't fill the disk.
    /// </summary>
    private void QuarantineCorruptFile()
    {
        try
        {
            if (!_files.Exists(_filePath))
                return;

            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            string corruptPath = _filePath + ".corrupt-" + stamp;

            _files.Move(_filePath, corruptPath, overwrite: true);
            _logger.LogWarning("Quarantined unreadable data file {FileName} -> {CorruptName}",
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

            // The stamp is fixed-width, so an ordinal sort is chronological.
            var stale = new List<string>(_files.ListFiles(directory, FileName + ".corrupt-*"));
            stale.Sort(StringComparer.Ordinal);
            int drop = stale.Count - QuarantineRetention;
            for (int i = 0; i < drop; i++)
                _files.Delete(stale[i]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to prune quarantined copies of {FileName}", FileName);
        }
    }

    /// <summary>
    /// Writes via a temp file and replace. Refuses (throws) while the last read failed, since the
    /// file still holds data nobody could read; other write errors are logged and swallowed.
    /// </summary>
    protected async Task ReadModifyWriteAsync<T>(Func<List<T>, List<T>> modifier)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_loadFailed)
            {
                throw new InvalidOperationException(
                    $"Refusing to save {FileName}: the last read failed, so its contents are unknown.");
            }

            List<T> items;
            if (_files.Exists(_filePath))
            {
                var json = await _files.ReadAllTextAsync(_filePath).ConfigureAwait(false);
                if (TryDeserialize<T>(json, out var deserialized))
                {
                    items = deserialized;
                }
                else
                {
                    // Otherwise corrupt data would make every later write fail forever.
                    QuarantineCorruptFile();
                    items = new List<T>();
                }
            }
            else
            {
                items = new List<T>();
            }

            items = modifier(items);

            string resultJson = JsonSerializer.Serialize(items, JsonOptions);
            string tmpPath = _filePath + ".tmp";
            string bakPath = _filePath + ".bak";

            await _files.WriteAllTextAsync(tmpPath, resultJson).ConfigureAwait(false);

            try
            {
                if (_files.Exists(_filePath))
                    _files.Replace(tmpPath, _filePath, bakPath);
                else
                    _files.Move(tmpPath, _filePath, overwrite: false);
            }
            catch (Exception ex)
            {
                // File.Replace fails on some filesystems; an overwriting move is close enough.
                _logger.LogDebug(ex, "Atomic replace of {FileName} failed; falling back to a move", FileName);
                _files.Move(tmpPath, _filePath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Failed to update {FileName}", FileName);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    protected async Task<T?> ReadByIdAsync<T>(string id, Func<T, string> idSelector)
    {
        var all = await ReadAsync<T>();
        foreach (var item in all)
        {
            if (string.Equals(idSelector(item), id, StringComparison.OrdinalIgnoreCase))
                return item;
        }

        return default;
    }
}
