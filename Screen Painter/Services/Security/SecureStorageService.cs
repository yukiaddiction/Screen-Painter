using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Services.Security;

public class SecureStorageService : ISecureStorageService
{
    private readonly ILogger<SecureStorageService> _logger;
    private readonly ISecureStorageFacade _storage;
    private readonly SecureKeyStore _keyStore;

    public SecureStorageService(ILogger<SecureStorageService> logger, ISecureStorageFacade? storage = null)
    {
        _logger = logger;
        _storage = storage ?? MauiSecureStorageFacade.Instance;
        _keyStore = new SecureKeyStore(_storage, logger);
    }

    public async Task<string> EncryptAndSaveAsync(string key, string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        // SecureStorageUnavailableException is left to propagate: an empty envelope would look
        // "saved" and only surface later as an authentication failure.
        var encKey = await _keyStore.GetEncryptionKeyAsync();
        return CredentialEnvelope.Encrypt(encKey, plainText);
    }

    public async Task<string?> DecryptAndGetAsync(string keyOrCipher)
    {
        if (string.IsNullOrEmpty(keyOrCipher))
            return null;

        if (CredentialEnvelope.IsEnvelope(keyOrCipher))
        {
            byte[] encKey;
            try
            {
                encKey = await _keyStore.GetEncryptionKeyAsync();
            }
            catch (SecureStorageUnavailableException ex)
            {
                // Callers treat null as "no credential": fails as unauthenticated, nothing overwritten.
                _logger.LogError(ex, "Cannot decrypt credential envelope — secure storage is unavailable");
                return null;
            }

            try
            {
                return CredentialEnvelope.Decrypt(encKey, keyOrCipher);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to decrypt credential envelope");
                return null;
            }
        }

        // Legacy: older versions stored a GUID key pointing at a plaintext value in platform SecureStorage.
        try
        {
            var legacy = await _storage.GetAsync(keyOrCipher);
            if (!string.IsNullOrEmpty(legacy))
                return legacy;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read legacy credential from SecureStorage");
        }

        return null;
    }

    public Task RemoveAsync(string key)
    {
        try
        {
            // Envelopes live in the account JSON; only legacy GUID entries need platform cleanup.
            if (!string.IsNullOrEmpty(key) && !CredentialEnvelope.IsEnvelope(key))
                _storage.Remove(key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove credential from SecureStorage for key {Key}", key);
        }

        return Task.CompletedTask;
    }

    /// <summary>Unused; superseded by <see cref="CredentialEnvelope"/>. Same key for AES and HMAC, IV not authenticated.</summary>
    private static string EncryptEnvelope(byte[] key, string plainText)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var iv = new byte[16];
        RandomNumberGenerator.Fill(iv);

        byte[] cipherBytes;
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var encryptor = aes.CreateEncryptor();
            using var ms = new MemoryStream();
            using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
            {
                cs.Write(plainBytes, 0, plainBytes.Length);
            }
            cipherBytes = ms.ToArray();
        }

        using var hmac = new HMACSHA256(key);
        var mac = hmac.ComputeHash(cipherBytes);

        using var envelope = new MemoryStream();
        envelope.Write(iv, 0, iv.Length);
        envelope.Write(mac, 0, mac.Length);
        envelope.Write(cipherBytes, 0, cipherBytes.Length);
        return Convert.ToBase64String(envelope.ToArray());
    }

    private static string? DecryptEnvelope(byte[] key, string envelopeBase64)
    {
        // Layout iv(16) || mac(32) || ciphertext, so the ciphertext starts at byte 48.
        var combined = Convert.FromBase64String(envelopeBase64);
        if (combined.Length <= 48)
            return null;

        var iv = new byte[16];
        var mac = new byte[32];
        var cipherBytes = new byte[combined.Length - 48];
        Array.Copy(combined, 0, iv, 0, 16);
        Array.Copy(combined, 16, mac, 0, 32);
        Array.Copy(combined, 48, cipherBytes, 0, cipherBytes.Length);

        using var hmac = new HMACSHA256(key);
        var expectedMac = hmac.ComputeHash(cipherBytes);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, mac))
            return null;

        byte[] plainBytes;
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            using var ms = new MemoryStream(cipherBytes);
            using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
            using var outMs = new MemoryStream();
            cs.CopyTo(outMs);
            plainBytes = outMs.ToArray();
        }

        return Encoding.UTF8.GetString(plainBytes);
    }
}
