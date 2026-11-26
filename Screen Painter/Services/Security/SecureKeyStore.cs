using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Services.Security;

/// <summary>
/// The master key can't be read or safely created; tell the user to retry. The alternative, minting
/// a replacement key, would make every saved credential permanently unreadable.
/// </summary>
public sealed class SecureStorageUnavailableException : Exception
{
    public SecureStorageUnavailableException(string message) : base(message)
    {
    }

    public SecureStorageUnavailableException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Loads the credential master key, creating one only when a successful read finds nothing stored.
/// A failed read, a damaged key or a failed save throws instead: replacing or caching an unsaved key
/// would orphan every credential encrypted under it.
/// </summary>
public sealed class SecureKeyStore
{
    public const string MasterKeyName = "ScreenPainter_MasterAesKey";

    private const int KeySizeBytes = 32;

    private readonly ISecureStorageFacade _storage;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private byte[]? _cachedKey;

    public SecureKeyStore(ISecureStorageFacade storage, ILogger logger)
    {
        _storage = storage;
        _logger = logger;
    }

    public async Task<byte[]> GetEncryptionKeyAsync()
    {
        if (_cachedKey != null)
            return _cachedKey;

        await _keyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cachedKey != null)
                return _cachedKey;

            string? stored;
            try
            {
                stored = await _storage.GetAsync(MasterKeyName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // No replacement key: the stored one still protects saved credentials, it just couldn't be read.
                _logger.LogError(ex, "Secure storage is unavailable; the master key was not replaced");
                throw new SecureStorageUnavailableException(
                    "Secure storage is unavailable. Saved credentials were not modified; try again.", ex);
            }

            if (!string.IsNullOrEmpty(stored))
            {
                _cachedKey = ParseStoredKey(stored);
                return _cachedKey;
            }

            var newKey = RandomNumberGenerator.GetBytes(KeySizeBytes);

            try
            {
                await _storage.SetAsync(MasterKeyName, Convert.ToBase64String(newKey)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Not cached: a key that never reached storage would be lost at next start with its data.
                _logger.LogError(ex, "Could not persist a new master key; it was discarded");
                throw new SecureStorageUnavailableException(
                    "Could not store the encryption key. Try again.", ex);
            }

            _cachedKey = newKey;
            return newKey;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private byte[] ParseStoredKey(string stored)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(stored);
        }
        catch (FormatException ex)
        {
            _logger.LogError(ex, "Stored master key is not valid base64; it was not replaced");
            throw new SecureStorageUnavailableException(
                "The stored encryption key is damaged. Saved credentials were not modified.", ex);
        }

        if (key.Length != KeySizeBytes)
        {
            _logger.LogError("Stored master key is {Length} bytes, expected {Expected}; it was not replaced",
                key.Length, KeySizeBytes);
            throw new SecureStorageUnavailableException(
                "The stored encryption key has the wrong length. Saved credentials were not modified.");
        }

        return key;
    }
}
