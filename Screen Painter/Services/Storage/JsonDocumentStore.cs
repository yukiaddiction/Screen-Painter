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
/// The read/write policy for one JSON document file.
///
/// <para>
/// The flags are per store on purpose. A cache may treat every bad read as "nothing cached", while a
/// file holding user data must never let a save overwrite contents that could not be read. The store
/// implements both rules; the caller has to state which one its file needs instead of inheriting a
/// default by accident.
/// </para>
/// </summary>
public sealed class JsonDocumentStoreOptions
{
    /// <summary>
    /// When set, a file that is not valid JSON is moved aside as
    /// <c>name.corrupt-yyyyMMddHHmmss</c> before the load reports "no document". When clear, the file
    /// is left in place and the next save replaces it.
    /// </summary>
    public required bool QuarantineOnCorruptJson { get; init; }

    /// <summary>
    /// When set, a read that failed for a reason other than corruption latches the store shut: every
    /// save throws until a later load succeeds. When clear, saves are allowed — correct only for a
    /// file whose loss is not data loss (a regenerable cache).
    /// </summary>
    public required bool BlockSaveAfterFailedLoad { get; init; }

    /// <summary>Whether the file is written for a person to read or compact for the app.</summary>
    public required bool Indented { get; init; }

    /// <summary>
    /// How many timestamped quarantine copies of the file are kept before the oldest is pruned.
    /// </summary>
    public int QuarantineRetention { get; init; } = 3;
}

/// <summary>
/// One JSON document persisted in one file, with an explicit failure policy.
///
/// <para>
/// Three bad reads are kept apart here because conflating them loses data: a missing file really is
/// "no document"; a file that is not JSON is corrupt and is either quarantined or left for the next
/// save, depending on <see cref="JsonDocumentStoreOptions.QuarantineOnCorruptJson"/>; a file that
/// cannot be read at all is an error that must reach the caller and, when configured, must block the
/// next save so the unread contents are not overwritten.
/// </para>
///
/// <para>
/// No MAUI dependency, so it compile-links into the unit-test assembly with an
/// <see cref="IFileStore"/> double and the policy is asserted directly. Writes reuse the same
/// temporary-file + atomic-replace sequence as <see cref="JsonFileRepository"/>.
/// </para>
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

    /// <summary>
    /// Set when the last read failed for a reason that is not corruption. When
    /// <see cref="JsonDocumentStoreOptions.BlockSaveAfterFailedLoad"/> is set, writes are refused
    /// while it remains set: the file still holds data nobody could read, and overwriting it would
    /// destroy it for good.
    /// </summary>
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

    /// <summary>
    /// Reads the whole document.
    ///
    /// <para>
    /// Returns <c>null</c> when the file does not exist (or holds JSON <c>null</c>), which is a real
    /// "nothing stored yet" answer. A corrupt file also yields <c>null</c>, after the configured
    /// quarantine. A read that fails for any other reason is rethrown, because "unreadable" must
    /// never look like "empty".
    /// </para>
    /// </summary>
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
            // Unreadable is not empty. Latch the failure so a save cannot overwrite data that still
            // exists, and let the caller see the error instead of an innocent "no document".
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
    /// Writes the whole document through a temporary file and an atomic replace.
    ///
    /// <para>
    /// Throws <see cref="InvalidOperationException"/> when the store is latched by a failed load and
    /// <see cref="JsonDocumentStoreOptions.BlockSaveAfterFailedLoad"/> is set. Other failures
    /// propagate to the caller, which knows whether a lost write matters.
    /// </para>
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
                // File.Replace can fail on some filesystems; fall back to an overwriting move so
                // the write still lands atomically enough.
                _logger.LogDebug(ex, "Atomic replace of {FileName} failed; falling back to a move", FileName);
                _files.Move(tmpPath, _filePath, overwrite: true);
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Moves an unreadable file aside under a timestamped name, so a later write starts clean
    /// without destroying the evidence. Copies are pruned so repeated corruption cannot fill the
    /// app's data directory.
    /// </summary>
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

            // Names sort chronologically because the stamp is fixed-width and leading.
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
