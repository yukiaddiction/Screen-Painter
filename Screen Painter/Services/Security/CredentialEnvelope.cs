using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Screen_Painter.Services.Security;

/// <summary>
/// The AES-CBC plus HMAC-SHA256 envelope that protects stored credentials.
///
/// <para>Layout: <c>base64(iv(16) || mac(32) || ciphertext)</c> with a version prefix.</para>
///
/// <para>
/// SP1 derived nothing: the master key was used directly as the AES key <b>and</b> as the HMAC key,
/// so the two primitives shared one secret and the IV was not authenticated at all. SP2 derives two
/// independent subkeys from the master with HKDF and authenticates the IV together with the
/// ciphertext. Existing SP1 envelopes stay readable so saved accounts keep working; every new write
/// is SP2.
/// </para>
///
/// <para>Pure BCL, so it compile-links into the unit-test assembly.</para>
/// </summary>
public static class CredentialEnvelope
{
    public const string PrefixV1 = "SP1:";
    public const string PrefixV2 = "SP2:";

    private const int IvLength = 16;
    private const int MacLength = 32;
    private const int KeyLength = 32;

    private static readonly byte[] EncryptionInfo = Encoding.UTF8.GetBytes("ScreenPainter:enc");
    private static readonly byte[] MacInfo = Encoding.UTF8.GetBytes("ScreenPainter:mac");

    /// <summary>True when the value is an envelope of either version.</summary>
    public static bool IsEnvelope(string? value)
        => value != null
           && (value.StartsWith(PrefixV1, StringComparison.Ordinal) || value.StartsWith(PrefixV2, StringComparison.Ordinal));

    public static byte[] DeriveEncryptionKey(byte[] masterKey)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, KeyLength, info: EncryptionInfo);

    public static byte[] DeriveMacKey(byte[] masterKey)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, KeyLength, info: MacInfo);

    /// <summary>Encrypts into a current-version (SP2) envelope.</summary>
    public static string Encrypt(byte[] masterKey, string plainText)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var iv = RandomNumberGenerator.GetBytes(IvLength);
        var cipherBytes = AesCbc(DeriveEncryptionKey(masterKey), iv, plainBytes);
        var mac = ComputeMac(DeriveMacKey(masterKey), iv, cipherBytes);

        using var envelope = new MemoryStream();
        envelope.Write(iv, 0, iv.Length);
        envelope.Write(mac, 0, mac.Length);
        envelope.Write(cipherBytes, 0, cipherBytes.Length);
        return PrefixV2 + Convert.ToBase64String(envelope.ToArray());
    }

    /// <summary>
    /// Decrypts an SP1 or SP2 envelope. Returns null for anything malformed, for a failed MAC, or
    /// for a value that is not an envelope at all.
    /// </summary>
    public static string? Decrypt(byte[] masterKey, string? envelope)
    {
        if (masterKey == null || masterKey.Length == 0 || string.IsNullOrEmpty(envelope))
            return null;

        if (envelope.StartsWith(PrefixV2, StringComparison.Ordinal))
            return DecryptV2(masterKey, envelope.Substring(PrefixV2.Length));

        if (envelope.StartsWith(PrefixV1, StringComparison.Ordinal))
            return DecryptV1(masterKey, envelope.Substring(PrefixV1.Length));

        return null;
    }

    private static string? DecryptV2(byte[] masterKey, string base64)
    {
        if (!TrySplit(base64, out var iv, out var mac, out var cipherBytes))
            return null;

        if (!MacMatches(DeriveMacKey(masterKey), iv, cipherBytes, mac))
            return null;

        return OpenAes(DeriveEncryptionKey(masterKey), iv, cipherBytes);
    }

    /// <summary>
    /// SP1: master key used directly for both primitives, MAC over the ciphertext only. Kept only so
    /// credentials saved by earlier versions remain readable.
    /// </summary>
    private static string? DecryptV1(byte[] masterKey, string base64)
    {
        if (!TrySplit(base64, out var iv, out var mac, out var cipherBytes))
            return null;

        using (var hmac = new HMACSHA256(masterKey))
        {
            if (!CryptographicOperations.FixedTimeEquals(hmac.ComputeHash(cipherBytes), mac))
                return null;
        }

        return OpenAes(masterKey, iv, cipherBytes);
    }

    private static bool TrySplit(string base64, out byte[] iv, out byte[] mac, out byte[] cipherBytes)
    {
        iv = Array.Empty<byte>();
        mac = Array.Empty<byte>();
        cipherBytes = Array.Empty<byte>();

        byte[] combined;
        try
        {
            combined = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (combined.Length <= IvLength + MacLength)
            return false;

        iv = new byte[IvLength];
        mac = new byte[MacLength];
        cipherBytes = new byte[combined.Length - IvLength - MacLength];
        Buffer.BlockCopy(combined, 0, iv, 0, IvLength);
        Buffer.BlockCopy(combined, IvLength, mac, 0, MacLength);
        Buffer.BlockCopy(combined, IvLength + MacLength, cipherBytes, 0, cipherBytes.Length);
        return true;
    }

    private static byte[] ComputeMac(byte[] macKey, byte[] iv, byte[] cipherBytes)
    {
        // The IV is authenticated with the ciphertext: an attacker who rewrites it must not be able
        // to steer the first plaintext block while the MAC still verifies.
        var authenticated = new byte[iv.Length + cipherBytes.Length];
        Buffer.BlockCopy(iv, 0, authenticated, 0, iv.Length);
        Buffer.BlockCopy(cipherBytes, 0, authenticated, iv.Length, cipherBytes.Length);

        using var hmac = new HMACSHA256(macKey);
        return hmac.ComputeHash(authenticated);
    }

    private static bool MacMatches(byte[] macKey, byte[] iv, byte[] cipherBytes, byte[] expectedMac)
    {
        var actual = ComputeMac(macKey, iv, cipherBytes);
        return CryptographicOperations.FixedTimeEquals(actual, expectedMac);
    }

    private static byte[] AesCbc(byte[] key, byte[] iv, byte[] input)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        using var ms = new MemoryStream();
        using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
        {
            cs.Write(input, 0, input.Length);
        }

        return ms.ToArray();
    }

    private static string? OpenAes(byte[] key, byte[] iv, byte[] cipherBytes)
    {
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            using var ms = new MemoryStream(cipherBytes);
            using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
            using var outMs = new MemoryStream();
            cs.CopyTo(outMs);
            return Encoding.UTF8.GetString(outMs.ToArray());
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
