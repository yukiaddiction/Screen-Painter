using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Services.Security;

/// <summary>
/// Raised when the master key cannot be read or safely created.
///
/// <para>
/// It exists so callers can tell the user "secure storage unavailable, retry" — the one thing that
/// must never happen instead is minting a replacement key, because that makes every credential
/// already saved under the old key permanently unreadable.
/// </para>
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
/// Reads, and only when genuinely absent creates, the AES key that protects stored credentials.
///
/// <para>
/// The rule this class exists for: a new key is generated <b>only</b> when the read completed and
/// reported that nothing is stored. A read that threw means the existing key is still there and
/// still protects the saved envelopes — the app just could not see it — so the only safe action is
/// to fail and let the user retry.
/// </para>
///
/// <para>
/// A key that could not be persisted is never cached either: it would encrypt credentials that
/// become unreadable on the next start.
/// </para>
///
/// <para>
/// Pure BCL plus logging abstractions, so it compile-links into the unit-test assembly.
/// </para>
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
                // Deliberately no replacement key: the stored key still protects every saved
                // credential, it just could not be read this time.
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
                // Not cached on purpose: a key that never reached storage is lost at the next start,
                // and anything encrypted with it would be unreadable.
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
            // A damaged key cannot decrypt anything, but replacing it silently would destroy the
            // same data just as surely, so this is an error the user has to see.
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
